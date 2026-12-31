using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Services.Preview;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class ParityRegressionTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _tempDir;

    public ParityRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static void Walk(Node? node, List<ElementNode> elements, List<string> texts, List<string> titles, int depth = 0)
    {
        if (node == null || depth > 40) return;
        if (node is Component comp)
        {
            Walk(BuildNode(comp), elements, texts, titles, depth + 1);
            return;
        }
        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
            texts.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content))
            texts.Add(t.Content);
        if (node is ElementNode el)
        {
            elements.Add(el);
            var titleVal = el.Attributes["title"];
            if (!string.IsNullOrEmpty(titleVal))
                titles.Add(titleVal);
            foreach (var child in el.Children)
                Walk(child, elements, texts, titles, depth + 1);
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

    private sealed class FakeLocalSendService : ILocalSendService
    {
        public bool Enabled { get; set; }
        public string? LastError => null;
        public int ListeningPort => 53317;
        public string Alias { get; set; } = "TestMac";
        public string ReceiveDirectory { get; set; } = "";
        public Func<LocalSendIncomingRequest, CancellationToken, Task<LocalSendReceiveDecision>>? ConfirmReceiveAsync { get; set; }
        public Func<CancellationToken, Task<string?>>? RequestPinAsync { get; set; }
        public Task StartReceivingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopReceivingAsync() => Task.CompletedTask;
        public Task SetEnabledAsync(bool enabled) { Enabled = enabled; return Task.CompletedTask; }
        public Task<LocalSendDevice> ConnectByAddressAsync(string address, int port, CancellationToken cancellationToken)
            => Task.FromResult(new LocalSendDevice("Peer", "FP", address, port, "http"));
        public Task SendAsync(LocalSendDevice device, IReadOnlyList<string> paths) => Task.CompletedTask;
    }

    private sealed class StubFileService : IFileService
    {
        private readonly string _root;
        public StubFileService(string root) => _root = root;
        public string HomeDirectory => _root;
        public string RootDirectory => _root;
        public string TrashDirectory => Path.Combine(_root, ".trash");
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return [];
            await Task.CompletedTask;
        }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(Directory.Exists(path) || File.Exists(path));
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
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class StubArchiveService : IArchiveService
    {
        public bool IsArchiveFile(string filePath) => filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(string archivePath, string internalPath = "", string? password = null)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public Task ExtractAsync(string archivePath, string destinationPath, IProgress<ArchiveProgress>? progress = null, CancellationToken ct = default, string? password = null)
            => Task.CompletedTask;
        public Task<string> ExtractEntryToTempAsync(string archivePath, string entryKey, string? password = null)
            => Task.FromResult(string.Empty);
        public bool IsEncrypted(string archivePath) => false;
        public Task<string> CompressAsync(CompressOptions options, IProgress<ArchiveProgress>? progress = null, CancellationToken ct = default)
            => Task.FromResult(string.Empty);
    }

    private static FileListViewModel CreateFileListVm(IServiceProvider services, string path)
    {
        var fs = services.GetRequiredService<IFileService>();
        var settings = services.GetService<ISettingsService>();
        var pm = services.GetService<PluginManager>();
        return new FileListViewModel(
            new NavigationViewModel(fs) { CurrentPath = path, IsHomePage = false },
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
    }

    private ServiceProvider CreateShellServices(out FakeSettingsService settings)
    {
        settings = new FakeSettingsService();
        var fs = new StubFileService(_tempDir);
        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<PluginManager>();
        sc.AddTransient<FileListViewModel>(sp => CreateFileListVm(sp, _tempDir));
        return sc.BuildServiceProvider();
    }

    private static FileSystemEntry MakeEntry(string fullPath, bool isDir = false, long size = 128) => new()
    {
        Name = Path.GetFileName(fullPath.TrimEnd('/')),
        FullPath = fullPath,
        IsDirectory = isDir,
        Extension = isDir ? "" : Path.GetExtension(fullPath),
        Size = size,
        LastModified = DateTime.UtcNow
    };

    // ── 1. Context Menu & PopupGlass ──

    [Fact]
    public void ContextMenu_FileArchiveMoveToLocalSendBlankAndCascade_MatchParity()
    {
        var parentDir = Path.Combine(_tempDir, "parent");
        var movedFolder = Path.Combine(parentDir, "myfolder");
        var childDir = Path.Combine(movedFolder, "child");
        var pinnedDir = Path.Combine(_tempDir, "pinned_target");
        Directory.CreateDirectory(childDir);
        Directory.CreateDirectory(pinnedDir);

        var zipPath = Path.Combine(parentDir, "release.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = zip.CreateEntry("hello.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("ok");
        }

        var localSend = new FakeLocalSendService { Enabled = false };
        var settings = new FakeSettingsService();
        var fs = new StubFileService(_tempDir);
        var archive = new StubArchiveService();
        var sp = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IFileService>(fs)
            .AddSingleton<ILocalSendService>(localSend)
            .AddSingleton<IArchiveService>(archive)
            .BuildServiceProvider();

        var vm = CreateFileListVm(sp, parentDir);
        vm.PinnedFolders.Add(new PinnedFolder { DisplayName = "置顶目录", FolderPath = pinnedDir });
        vm.PinnedFolders.Add(new PinnedFolder { DisplayName = "自己", FolderPath = movedFolder });
        vm.PinnedFolders.Add(new PinnedFolder { DisplayName = "子目录", FolderPath = childDir });
        vm.PinnedFolders.Add(new PinnedFolder { DisplayName = "当前父级", FolderPath = parentDir });

        // LocalSend hidden when disabled; MoveTo excludes self, child, current parent; pinned comes first
        var folderCtx = new ContextMenuContext
        {
            FileList = vm,
            Services = sp,
            TargetEntry = MakeEntry(movedFolder, isDir: true),
            SelectedEntries = [MakeEntry(movedFolder, isDir: true)]
        };
        var folderMenu = AwContextMenuBuilder.BuildFileMenu(folderCtx);
        Assert.Equal(["拷贝", "剪切", "删除"], folderMenu.Where(m => m.IsQuickAction).Select(m => m.Label).ToArray());
        Assert.DoesNotContain(folderMenu, m => m.Label == "发送");
        var moveTo = Assert.Single(folderMenu, m => m.Label == "移动到");
        var moveLabels = moveTo.SubMenuItems!.Select(s => s.Label).ToArray();
        Assert.Equal("置顶目录", moveLabels[0]);
        Assert.DoesNotContain("自己", moveLabels);
        Assert.DoesNotContain("子目录", moveLabels);
        Assert.DoesNotContain("当前父级", moveLabels);

        // LocalSend visible when enabled + archive 解压 submenu
        localSend.Enabled = true;
        var zipMenu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
        {
            FileList = vm,
            Services = sp,
            TargetEntry = MakeEntry(zipPath),
            SelectedEntries = [MakeEntry(zipPath)]
        });
        var send = Assert.Single(zipMenu, m => m.Label == "发送");
        Assert.Contains(send.SubMenuItems!, s => s.Label.Contains("LocalSend"));
        var extract = Assert.Single(zipMenu, m => m.Label == "解压");
        Assert.NotNull(extract.SubMenuItems);
        Assert.Equal(4, extract.SubMenuItems!.Count);
        Assert.Contains(extract.SubMenuItems!, s => s.Label.Contains("其他位置"));
        Assert.Contains(extract.SubMenuItems!, s => s.Label.Contains("当前文件夹"));
        Assert.Contains(extract.SubMenuItems!, s => s.Label.Contains("release"));
        Assert.Contains(extract.SubMenuItems!, s => s.Label.Contains("智能解压"));

        // Blank menu: ⌘V shortcut + Git submenu when GitContext present
        var blankMenu = AwContextMenuBuilder.BuildBlankMenu(new ContextMenuContext
        {
            FileList = vm,
            Services = sp,
            HasClipboardItems = true,
            GitContext = new GitContext(parentDir, [parentDir], [new GitPathState("a.txt", ' ', 'M')], Head: "main", FollowFile: false),
            OnOpenGitWorkspace = () => { }
        });
        Assert.Equal("⌘V", blankMenu.Single(m => m.Label == "粘贴").Shortcut);
        Assert.Contains(blankMenu, m => m.Label == "Git");

        // 3rd-level cascading submenu & ReplaceItems behavior
        var nested = new List<ContextMenuEntry>
        {
            new("拓展", null, () => { }, SubMenuItems:
            [
                new("测试插件", null, () => { }, SubMenuItems:
                [
                    new("执行命令", null, () => { })
                ])
            ])
        };
        var menuView = new AwContextMenuView { Items = nested };
        var pathField = typeof(AwContextMenuView).GetField("_openSubmenuPath", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var setMethod = typeof(AwContextMenuView).GetMethod("SetOpenSubmenuIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
        setMethod.Invoke(menuView, [0, 0]);
        setMethod.Invoke(menuView, [1, 0]);
        var elements = new List<ElementNode>();
        var texts = new List<string>();
        var titles = new List<string>();
        Walk(BuildNode(menuView), elements, texts, titles);
        Assert.Contains("拓展", texts);
        Assert.Contains("测试插件", texts);
        Assert.Contains("执行命令", texts);

        menuView.ReplaceItems(nested, resetSubmenu: false);
        Assert.Equal(2, ((List<int>)pathField.GetValue(menuView)!).Count);
        menuView.ReplaceItems(nested, resetSubmenu: true);
        Assert.Empty((List<int>)pathField.GetValue(menuView)!);
    }

    [Fact]
    public void ContextMenu_CompactMetrics_FrostedGlass_AndNonEmojiReturnShortcut()
    {
        // 1. Compact CSS metrics matching Avalonia (190px min width, 31px rows, 56px quick row, 9px separators)
        var css = AwContextMenuView.MenuStyleSheetCss;
        Assert.DoesNotContain("gap: 1px;", css);
        Assert.Contains("gap: 0;", css);
        Assert.Contains("min-width: 190px;", css);
        Assert.Contains("padding: 8px 4px 4px 4px;", css);
        Assert.Contains("height: 31px;\n  min-height: 31px;\n  max-height: 31px;", css);
        Assert.Contains("padding: 0 10px;", css);
        Assert.Contains("line-height: 18px;", css);
        Assert.Contains("margin: 4px 6px;", css);
        Assert.Contains("width: 44px;\n  height: 44px;", css);

        // 2. EstimateMenuDimensions: 3 quick actions + auto sep + 14 rows + 6 internal seps (7 seps total) == 565px
        var fullMenu = new List<ContextMenuEntry>
        {
            new("拷贝", null, () => { }, Shortcut: "⌘C", IsQuickAction: true),
            new("剪切", null, () => { }, Shortcut: "⌘X", IsQuickAction: true),
            new("删除", null, () => { }, Shortcut: "⌘⌫", IsQuickAction: true),
            new("打开", null, () => { }),
            new("打开方式", null, () => { }),
            ContextMenuEntry.Separator(),
            new("重命名", null, () => { }, Shortcut: "↩"),
            new("复制", null, () => { }),
            ContextMenuEntry.Separator(),
            new("移动", null, () => { }),
            new("拷贝路径", null, () => { }),
            ContextMenuEntry.Separator(),
            new("标签", null, () => { }),
            ContextMenuEntry.TagDotsRow(null, _ => { }),
            ContextMenuEntry.Separator(),
            new("解压", null, () => { }),
            new("压缩", null, () => { }),
            ContextMenuEntry.Separator(),
            new("发送", null, () => { }),
            new("分享", null, () => { }),
            ContextMenuEntry.Separator(),
            new("显示简介", null, () => { }),
            new("扩展", null, () => { })
        };
        var (_, estH) = AwContextMenuView.EstimateMenuDimensions(fullMenu, isSubmenu: false);
        Assert.Equal(565f, estH);

        // Submenu uses the exact same compact metrics: 12 + 3*31 + 9 = 114px
        var subItems = new List<ContextMenuEntry>
        {
            new("项一", null, () => { }),
            ContextMenuEntry.Separator(),
            new("项二", null, () => { }),
            new("项三", null, () => { })
        };
        Assert.Equal(114f, AwContextMenuView.EstimateMenuDimensions(subItems, isSubmenu: true).Height);

        // 3. Shortcut font avoids Apple Color Emoji so ↩ renders cleanly in Menlo
        Assert.Contains("font-family: var(--font-shortcut);", css);
        Assert.DoesNotContain("font-family: var(--font-ui);", css);
        Assert.Contains("font-size: 13px;", css);
        foreach (var tokens in new[] { ThemeStylesheet.LightTokens, ThemeStylesheet.DarkTokens })
        {
            var shortcutLine = tokens
                .Split('\n')
                .First(l => l.Contains("--font-shortcut:", StringComparison.Ordinal));
            Assert.DoesNotContain("Apple Color Emoji", shortcutLine);
            Assert.Contains("Menlo", shortcutLine);
        }
        Assert.Equal("↩", AwContextMenuView.NormalizeShortcutText("↩\uFE0F"));

        // 4. In-window glass layer (Light & Dark): GPU live blur + 0.5px rim + PopupGlass shadow
        var renameItems = new List<ContextMenuEntry>
        {
            new("重命名", null, () => { }, Shortcut: "↩\uFE0F")
        };

        void CollectGlass(Node? n, List<AwBackdropGlassSurface> acc)
        {
            if (n == null) return;
            if (n is AwBackdropGlassSurface g) acc.Add(g);
            if (n is ElementNode en)
                foreach (var c in en.Children) CollectGlass(c, acc);
        }

        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        var inWindowView = new AwContextMenuView { Items = renameItems, IsNativePopupHost = false };
        var elements = new List<ElementNode>();
        var texts = new List<string>();
        var titles = new List<string>();
        var rawTree = BuildNode(inWindowView);
        var glassNodes = new List<AwBackdropGlassSurface>();
        CollectGlass(rawTree, glassNodes);
        Walk(rawTree, elements, texts, titles);

        var inWindowGlass = Assert.Single(glassNodes);
        Assert.True(inWindowGlass.IsPopupGlass);
        Assert.True(inWindowGlass.ForceLiveBlur);
        Assert.Equal(18f, inWindowGlass.BlurRadius);
        Assert.Equal(0.5f, inWindowGlass.RimThickness);
        Assert.Equal(ShadowPreset.PopupGlass, inWindowGlass.OuterShadow);
        Assert.Contains(elements, e => e.Class.Text.Contains("ctx-menu-shortcut", StringComparison.Ordinal) && e.Children.OfType<TextNode>().Any(t => t.Text == "↩"));

        ThemeStylesheet.Apply(dark: true, themedBackdrop: false);
        var darkGlassNodes = new List<AwBackdropGlassSurface>();
        CollectGlass(BuildNode(new AwContextMenuView { Items = renameItems, IsNativePopupHost = false }), darkGlassNodes);
        var darkGlass = Assert.Single(darkGlassNodes);
        Assert.True(darkGlass.IsPopupGlass);
        Assert.True(darkGlass.ForceLiveBlur);
        Assert.Equal(24f, darkGlass.BlurRadius);
        Assert.Equal(0.5f, darkGlass.RimThickness);
        Assert.Equal(ShadowPreset.PopupGlass, darkGlass.OuterShadow);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);

        // 5. Native popup glass layer: translucent tint (alpha <= 102 Light) + 0.5px rim + HUDWindow material
        var nativeView = new AwContextMenuView { Items = renameItems, IsNativePopupHost = true };
        var nativeTree = BuildNode(nativeView);
        var nativeEls = new List<ElementNode>();
        var nativeTexts = new List<string>();
        var nativeTitles = new List<string>();
        Walk(nativeTree, nativeEls, nativeTexts, nativeTitles);
        Assert.Contains(nativeEls, e => e is DrawingSurface ds && ds.Draw != null);
        Assert.InRange(AwContextMenuView.NativeLightTintAlpha, (byte)1, (byte)102);
        Assert.Equal(0.5f, AwContextMenuView.GlassRimThickness);
        Assert.Equal(13L, MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PopupVisualEffectMaterial);
    }

    [Fact]
    public void NativeContextMenu_BackdropSlice_And_SetNativeBackdrop_RenderCleanly()
    {
        // 1. CopyAwBitmapToSkBitmap preserves exact RGB channel order for both Bgra8888 and Rgba8888
        using (var bgraAw = new global::AwAUI.Graphics.Bitmap(new global::AwAUI.PixelSize(4, 4), global::AwAUI.Graphics.PixelFormat.Bgra8888))
        {
            bgraAw.Clear(global::AwAUI.Color.FromRgba(200, 100, 40, 255));
            using var skFromBgra = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.CopyAwBitmapToSkBitmap(bgraAw);
            Assert.NotNull(skFromBgra);
            var px = skFromBgra!.GetPixel(2, 2);
            Assert.Equal(200, px.Red);
            Assert.Equal(100, px.Green);
            Assert.Equal(40, px.Blue);
            Assert.Equal(255, px.Alpha);
        }
        using (var rgbaAw = new global::AwAUI.Graphics.Bitmap(new global::AwAUI.PixelSize(4, 4), global::AwAUI.Graphics.PixelFormat.Rgba8888))
        {
            rgbaAw.Clear(global::AwAUI.Color.FromRgba(200, 100, 40, 255));
            using var skFromRgba = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.CopyAwBitmapToSkBitmap(rgbaAw);
            Assert.NotNull(skFromRgba);
            var px = skFromRgba!.GetPixel(2, 2);
            Assert.Equal(200, px.Red);
            Assert.Equal(100, px.Green);
            Assert.Equal(40, px.Blue);
            Assert.Equal(255, px.Alpha);
        }

        // 2x Retina parent snapshot: logical 400x300 -> 800x600 solid warm coral
        var parentScreenRect = new global::AwAUI.Rect(100f, 100f, 400f, 300f);
        using var parentSnap = new SKBitmap(new SKImageInfo(800, 600, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var c = new SKCanvas(parentSnap))
            c.Clear(new SKColor(220, 120, 60, 255));

        // 2a. Fully inside parent window (touching top-left edge to verify Clamp prevents dark bleed)
        var insideMenuRect = new global::AwAUI.Rect(100f, 100f, 120f, 150f);
        using (var insideSlice = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.BuildMenuBackdropSlice(
            parentSnap, parentScreenRect, insideMenuRect, isDark: false, out var insideOverlap))
        {
            Assert.NotNull(insideSlice);
            Assert.Equal(240, insideSlice!.Width);
            Assert.Equal(300, insideSlice.Height);
            Assert.Equal(0f, insideOverlap.Left, 2);
            Assert.Equal(0f, insideOverlap.Top, 2);
            Assert.Equal(120f, insideOverlap.Width, 2);
            Assert.Equal(150f, insideOverlap.Height, 2);
            var edgePx = insideSlice.GetPixel(0, 0);
            Assert.InRange(edgePx.R * 255f, 215f, 225f);
            Assert.InRange(edgePx.G * 255f, 115f, 125f);
            Assert.InRange(edgePx.B * 255f, 55f, 65f);
            Assert.Equal(1f, edgePx.A, 3);
        }

        // 2b. Partially overhanging outside right & bottom edges of parent window
        var overhangMenuRect = new global::AwAUI.Rect(420f, 340f, 200f, 160f);
        var overhangSlice = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.BuildMenuBackdropSlice(
            parentSnap, parentScreenRect, overhangMenuRect, isDark: true, out var overhangOverlap);
        Assert.NotNull(overhangSlice);
        Assert.Equal(160, overhangSlice!.Width);  // 80 logical * 2
        Assert.Equal(120, overhangSlice.Height); // 60 logical * 2
        Assert.Equal(0f, overhangOverlap.Left, 2);
        Assert.Equal(0f, overhangOverlap.Top, 2);
        Assert.Equal(80f, overhangOverlap.Width, 2);
        Assert.Equal(60f, overhangOverlap.Height, 2);

        // 2c. Completely outside parent window -> null slice & empty overlap
        var outsideMenuRect = new global::AwAUI.Rect(600f, 500f, 200f, 160f);
        var outsideSlice = MacExplorer.AwAUI.Platform.MacOS.MacNativeContextMenuHost.BuildMenuBackdropSlice(
            parentSnap, parentScreenRect, outsideMenuRect, isDark: false, out var outsideOverlap);
        Assert.Null(outsideSlice);
        Assert.Equal(0f, outsideOverlap.Width);
        Assert.Equal(0f, outsideOverlap.Height);

        // 3. AwContextMenuView.SetNativeBackdrop increments PaintVersion and Draw renders cleanly (overhang + null, Light & Dark)
        var nativeView = new AwContextMenuView
        {
            Items = [new("打开", null, () => { })],
            IsNativePopupHost = true
        };

        DrawingSurface FindNativeSurface(AwContextMenuView view)
        {
            var els = new List<ElementNode>();
            Walk(BuildNode(view), els, [], []);
            return Assert.Single(els.OfType<DrawingSurface>());
        }

        var dsBefore = FindNativeSurface(nativeView);
        var v0 = dsBefore.PaintVersion;

        nativeView.SetNativeBackdrop(overhangSlice, overhangOverlap);
        var dsAfter = FindNativeSurface(nativeView);
        Assert.NotEqual(v0, dsAfter.PaintVersion);
        Assert.True(dsAfter.PaintVersion > v0);

        foreach (var dark in new[] { false, true })
        {
            ThemeStylesheet.Apply(dark: dark, themedBackdrop: false);
            var ds = FindNativeSurface(nativeView);
            var dc = new global::AwAUI.Graphics.DrawingContext(256);
            var ctx = new DrawingSurfacePaintContext(dc, new global::AwAUI.Rect(0, 0, 200, 160), null!, null!, 2f);
            ds.Draw!(ctx);
        }

        // Clearing backdrop increments PaintVersion again and draws cleanly via exterior-only path
        var v1 = FindNativeSurface(nativeView).PaintVersion;
        nativeView.SetNativeBackdrop(null, default);
        var dsCleared = FindNativeSurface(nativeView);
        Assert.True(dsCleared.PaintVersion > v1);
        var dcCleared = new global::AwAUI.Graphics.DrawingContext(256);
        dsCleared.Draw!(new DrawingSurfacePaintContext(dcCleared, new global::AwAUI.Rect(0, 0, 200, 160), null!, null!, 2f));
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    // ── 2. SuperPreview + Quick Look + Native Preview Exports ──

    [Fact]
    public void SuperPreview_NativeExports_CacheSecurity_ActionBar_AndObjCMmFallback()
    {
        // Confirm AwDocumentPreviewHost P/Invokes me_document_preview_destroy (not missing release)
        var docDllImports = typeof(AwDocumentPreviewHost)
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Where(m => m.Name.StartsWith("me_document_preview_", StringComparison.Ordinal))
            .Select(m => m.Name)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("me_document_preview_destroy", docDllImports);
        Assert.DoesNotContain("me_document_preview_release", docDllImports);

        // Quick Look extra extensions include 3D/iWork/office-friendly formats, exclude .dwg
        Assert.True(AwQuickLookPreviewHost.IsExtraQuickLookExtension(".usdz"));
        Assert.True(AwQuickLookPreviewHost.IsExtraQuickLookExtension(".ics"));
        Assert.False(AwQuickLookPreviewHost.IsExtraQuickLookExtension(".dwg"));

        // AwPreviewHostPageCache enforces LRU byte/count limits
        using (var cache = new AwPreviewHostPageCache())
        {
            for (var i = 0; i < 8; i++)
                cache.Put(new AwPreviewPageCacheKey(i, 64, 64), new Bitmap(new global::AwAUI.Graphics.Bitmap(new global::AwAUI.PixelSize(64, 64), global::AwAUI.Graphics.PixelFormat.Bgra8888)));
            Assert.True(cache.Count <= 6);
        }

        // AwPreviewImageLoader rejects escaping / data: URIs
        Assert.ThrowsAny<Exception>(() => AwPreviewImageLoader.ResolveContainedOutputPath(_tempDir, "sess1", "data:image/png;base64,AAAA"));
        Assert.ThrowsAny<Exception>(() => AwPreviewImageLoader.ResolveContainedOutputPath(_tempDir, "sess1", "../../etc/passwd"));

        // ObjC++ .mm falls through to code viewer instead of MindMapPreviewView
        var objcMm = Path.Combine(_tempDir, "Sample.mm");
        File.WriteAllText(objcMm, "#import <AppKit/AppKit.h>\n@implementation Sample\n@end\n");
        var mmView = new SuperPreviewView(MakeEntry(objcMm), () => { });
        var elements = new List<ElementNode>();
        var texts = new List<string>();
        var titles = new List<string>();
        Walk(BuildNode(mmView), elements, texts, titles);
        Assert.Contains(texts, t => t.Contains("@implementation Sample"));

        // PreviewActionBar renders liquid glass pill with flat buttons
        var bar = new PreviewActionBar
        {
            State = new PreviewActionBarState
            {
                ShowRotate = true,
                ShowZoom = true,
                ShowCheckerboard = true,
                ShowQuickLook = true,
                ShowOpen = true,
                ShowReveal = true,
                ShowCopyPath = true
            }
        };
        elements.Clear();
        texts.Clear();
        titles.Clear();
        Walk(BuildNode(bar), elements, texts, titles);
        Assert.Contains("打开项目 (Enter)", titles);
        Assert.Contains("定位", titles);
        Assert.Contains("复制路径", titles);
        Assert.DoesNotContain("在访达中显示", texts);
        Assert.Contains(titles, t => t.Contains("旋转"));
    }

    // ── 3. Chromium Tab Strip Width Parity ──

    [Fact]
    public void ChromiumTabStrip_SingleTabMaintainsGenerousWidth_AndShrinksWhenCrowded()
    {
        var single = new ChromiumTabItem[]
        {
            new("t1", "xm", "M0,0", IsActive: true, CanClose: false)
        };

        // Unmeasured (ViewportWidth = 0): must NOT collapse to 112px; must stay >= 180px with flex:0 0
        var unmeasured = new ChromiumTabStripSurface { Tabs = single, ViewportWidth = 0f, OnNewTab = () => { } };
        var els = new List<ElementNode>();
        var txts = new List<string>();
        var titles = new List<string>();
        Walk(BuildNode(unmeasured), els, txts, titles);
        Assert.Contains(els, e => e.Style.Text?.Contains("flex:0 0 180px;width:180px;", StringComparison.Ordinal) == true);
        Assert.Contains(els, e => e.Style.Text?.Contains("flex-shrink:0;", StringComparison.Ordinal) == true);

        // Measured wide viewport: single tab stays 180..280px
        var widthsWide = ChromiumTabStripSurface.ComputeAdaptiveTabWidths(
            single,
            new Dictionary<string, TabGroupInfo>(),
            viewportWidth: 1000f,
            out var overflowWide);
        Assert.False(overflowWide);
        Assert.InRange(widthsWide[0], ChromiumTabStripSurface.MinPreferredTabWidth, ChromiumTabStripSurface.MaxPreferredTabWidth);

        // Crowded viewport: shrinks proportionally down to 112px floor and triggers horizontal overflow
        var many = Enumerable.Range(0, 14)
            .Select(i => new ChromiumTabItem($"t{i}", $"文件夹-{i}", "M0,0", IsActive: i == 0, CanClose: true))
            .ToArray();
        var widthsMany = ChromiumTabStripSurface.ComputeAdaptiveTabWidths(
            many,
            new Dictionary<string, TabGroupInfo>(),
            viewportWidth: 900f,
            out var overflowMany);
        Assert.True(overflowMany);
        Assert.All(widthsMany, w => Assert.Equal(ChromiumTabStripSurface.MinTabWidth, w, 2));
    }

    // ── 4. Gallery View Anti-Flicker & Wheel Scrolling ──

    [Fact]
    public void FileGallery_AntiFlickerCache_MiddleEntryDiff_AndFilmstripWheelController()
    {
        var entriesA = new[]
        {
            MakeEntry(Path.Combine(_tempDir, "a.png")),
            MakeEntry(Path.Combine(_tempDir, "b.png")),
            MakeEntry(Path.Combine(_tempDir, "c.png"))
        };
        var entriesB = new[]
        {
            entriesA[0],
            MakeEntry(Path.Combine(_tempDir, "b_renamed.png")),
            entriesA[2]
        };

        var equiv = typeof(FileGalleryView).GetMethod("EntriesEquivalent", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.True((bool)equiv.Invoke(null, [entriesA, entriesA])!);
        Assert.False((bool)equiv.Invoke(null, [entriesA, entriesB])!);

        // Filmstrip uses OnWheel handler, ScrollController, stable FullPath keys, symmetric rounded stage, 1px divider
        var gallery = new FileGalleryView { Entries = entriesA, SelectedEntry = entriesA[0] };
        var els = new List<ElementNode>();
        var txts = new List<string>();
        var titles = new List<string>();
        Walk(BuildNode(gallery), els, txts, titles);

        Assert.Contains(els, e => e.OnWheel != null && e.Style.Text?.Contains("overflow-x:auto", StringComparison.Ordinal) == true);
        Assert.Contains(els, e => e.Style.Text?.Contains("margin:4px 4px 0px 4px", StringComparison.Ordinal) == true);
        Assert.Contains(els, e => e.Style.Text?.Contains("var(--workspace-divider)", StringComparison.Ordinal) == true);
        Assert.Contains(els, e => (string?)e.Key == $"gallery-tile:{entriesA[1].FullPath}");
        Assert.DoesNotContain(els, e => (string?)e.Key == "gallery-tile:1");
    }

    // ── 5. Single-Instance Settings Tab & Per-Tab Virtual Page Isolation ──

    [Fact]
    public async Task MainShell_SettingsTabIsSingleInstance_AndNeverOverwritesDirectoryTab()
    {
        await using var sp = CreateShellServices(out _);
        var fl = CreateFileListVm(sp, _tempDir);
        var mainVm = new MainWindowViewModel(fl);
        var shell = new MainShellView(mainVm, sp);

        var openSettings = typeof(MainShellView).GetMethod("OpenSettingsTab", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var openDisks = typeof(MainShellView).GetMethod("OpenDisksTab", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var selectTabAt = typeof(MainShellView).GetMethod("SelectTabAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var closeTabAt = typeof(MainShellView).GetMethod("CloseTabAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var activePageProp = typeof(MainShellView).GetProperty("ActivePage", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var buildTabItems = typeof(MainShellView).GetMethod("BuildTabItems", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var navigateTo = typeof(MainShellView).GetMethod("NavigateTo", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Initial single directory tab
        Assert.Single(mainVm.Tabs);
        var dirTab = mainVm.Tabs[0];
        Assert.Equal("Files", activePageProp.GetValue(shell));

        // Open Settings -> creates NEW tab 2, keeps directory tab 1 untouched
        openSettings.Invoke(shell, [null, null, null]);
        Assert.Equal(2, mainVm.Tabs.Count);
        var settingsTab = mainVm.SelectedTab!;
        Assert.NotSame(dirTab, settingsTab);
        Assert.Equal("Settings", activePageProp.GetValue(shell));

        // Verify per-tab items reflect each tab's OWN page even when inactive
        var items = (List<ChromiumTabItem>)buildTabItems.Invoke(shell, null)!;
        Assert.Equal(2, items.Count);
        Assert.NotEqual("设置", items[0].Title);
        Assert.Equal("设置", items[1].Title);

        // Switch back to directory tab -> page restores to Files
        selectTabAt.Invoke(shell, [0]);
        Assert.Same(dirTab, mainVm.SelectedTab);
        Assert.Equal("Files", activePageProp.GetValue(shell));

        // Re-open Settings with target section -> reuses tab 2 (NO 3rd tab!)
        openSettings.Invoke(shell, ["about", null, null]);
        Assert.Equal(2, mainVm.Tabs.Count);
        Assert.Same(settingsTab, mainVm.SelectedTab);
        Assert.Equal("Settings", activePageProp.GetValue(shell));

        // OpenPluginMarketSearch also reuses the single Settings tab
        shell.OpenPluginMarketSearch("psd");
        Assert.Equal(2, mainVm.Tabs.Count);
        Assert.Same(settingsTab, mainVm.SelectedTab);

        // Navigating to a folder while on Settings opens a new tab instead of clobbering Settings
        navigateTo.Invoke(shell, [Path.Combine(_tempDir, "other")]);
        Assert.Equal(3, mainVm.Tabs.Count);
        Assert.NotSame(settingsTab, mainVm.SelectedTab);
        Assert.Equal("Files", activePageProp.GetValue(shell));
        var itemsAfterNav = (List<ChromiumTabItem>)buildTabItems.Invoke(shell, null)!;
        Assert.Equal("设置", itemsAfterNav[1].Title);

        // Disks tab is also single-instance per group and doesn't overwrite directory tab
        openDisks.Invoke(shell, null);
        Assert.Equal(4, mainVm.Tabs.Count);
        Assert.Equal("Disks", activePageProp.GetValue(shell));
        openDisks.Invoke(shell, null);
        Assert.Equal(4, mainVm.Tabs.Count);

        // Close Settings tab -> remaining tabs stay valid
        var settingsIdx = mainVm.Tabs.IndexOf(settingsTab);
        closeTabAt.Invoke(shell, [settingsIdx]);
        Assert.Equal(3, mainVm.Tabs.Count);
        Assert.DoesNotContain(settingsTab, mainVm.Tabs);
    }
}
