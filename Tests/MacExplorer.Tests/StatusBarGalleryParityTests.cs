using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class StatusBarGalleryParityTests : IDisposable
{
    private const string DisplayOptionsTitle = "网格显示选项";

    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private static readonly MethodInfo StatusBarCanAdoptPropsMethod =
        typeof(WorkspaceStatusBarView).GetMethod("CanAdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("WorkspaceStatusBarView.CanAdoptProps() not found.");

    private static readonly MethodInfo StatusBarPropsEqualMethod =
        typeof(WorkspaceStatusBarView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("WorkspaceStatusBarView.PropsEqual() not found.");

    private static readonly MethodInfo StatusBarAdoptPropsMethod =
        typeof(WorkspaceStatusBarView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("WorkspaceStatusBarView.AdoptProps() not found.");

    private readonly string _tempDir;

    public StatusBarGalleryParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-sb-gallery-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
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

    private static bool CanAdoptProps(WorkspaceStatusBarView current, WorkspaceStatusBarView next)
        => (bool)(StatusBarCanAdoptPropsMethod.Invoke(current, [next])
            ?? throw new InvalidOperationException("CanAdoptProps returned null."));

    private static bool PropsEqual(WorkspaceStatusBarView current, WorkspaceStatusBarView next)
        => (bool)(StatusBarPropsEqualMethod.Invoke(current, [next])
            ?? throw new InvalidOperationException("PropsEqual returned null."));

    private static void AdoptProps(WorkspaceStatusBarView current, WorkspaceStatusBarView next)
        => StatusBarAdoptPropsMethod.Invoke(current, [next]);

    private sealed class TreeSnapshot
    {
        public List<string> Texts { get; } = [];
        public HashSet<string> Classes { get; } = new(StringComparer.Ordinal);
    }

    private static TreeSnapshot Inspect(Node? root)
    {
        var snap = new TreeSnapshot();
        Walk(root, snap, 0);
        return snap;
    }

    private static void Walk(Node? node, TreeSnapshot snap, int depth)
    {
        if (node == null || depth > 40) return;

        if (node is Component comp)
        {
            Walk(BuildNode(comp), snap, depth + 1);
            return;
        }

        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
            snap.Texts.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content))
            snap.Texts.Add(t.Content);

        if (node is ElementNode el)
        {
            var cls = el.Class.Text;
            if (!string.IsNullOrWhiteSpace(cls))
            {
                foreach (var c in cls.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    snap.Classes.Add(c);
            }

            foreach (var child in el.Children)
                Walk(child, snap, depth + 1);
        }
    }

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

    private static ElementNode? FindByTitle(Node? node, string title)
    {
        if (node is ElementNode el)
        {
            if (string.Equals(TryGetAttribute(el, "title"), title, StringComparison.Ordinal))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindByTitle(child, title);
                if (found != null) return found;
            }
        }
        return null;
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
        public string HomeDirectory => _root;
        public string RootDirectory => _root;
        public string TrashDirectory => Path.Combine(_root, ".trash");
        private readonly string _root;

        public LocalTestFileService(string root) => _root = root;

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
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private (FileListViewModel Vm, ServiceProvider Services) CreateFileListViewModel(ViewMode initialMode)
    {
        var settings = new FakeSettingsService();
        var fs = new LocalTestFileService(_tempDir);
        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<PluginManager>();
        var sp = sc.BuildServiceProvider();
        var pm = sp.GetRequiredService<PluginManager>();
        var vm = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
        vm.SetViewMode(initialMode);
        return (vm, sp);
    }

    [Fact]
    public async Task GridMode_ShowsDisplayOptionsButton_AndOpensPopup()
    {
        var (vm, sp) = CreateFileListViewModel(ViewMode.Grid);
        await using var _ = sp;
        using var __ = vm;

        var beforeOpenCount = 0;
        var status = new WorkspaceStatusBarView(vm)
        {
            OnBeforeOpenPopup = () => beforeOpenCount++
        };

        var initialRoot = BuildNode(status);
        var optsBtn = FindByTitle(initialRoot, DisplayOptionsTitle);
        Assert.NotNull(optsBtn);
        Assert.Contains("ghost", optsBtn!.Class.Text ?? "");
        Assert.DoesNotContain("secondary", optsBtn.Class.Text ?? "");
        Assert.False(status.HasOpenPopup);
        Assert.DoesNotContain("ws-display-popup", Inspect(initialRoot).Classes);

        optsBtn.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.Equal(1, beforeOpenCount);
        Assert.True(status.HasOpenPopup);

        var openRoot = BuildNode(status);
        var activeBtn = FindByTitle(openRoot, DisplayOptionsTitle);
        Assert.NotNull(activeBtn);
        Assert.Contains("secondary", activeBtn!.Class.Text ?? "");
        var openSnap = Inspect(openRoot);
        Assert.Contains("ws-display-popup", openSnap.Classes);
        Assert.Contains("布局方式", openSnap.Texts);
        Assert.Contains("紧凑程度", openSnap.Texts);
        Assert.Contains("缩略图大小", openSnap.Texts);
    }

    [Fact]
    public async Task OpenPopupInGrid_SwitchToGallery_AutoClosesAndHidesButton_AndGridCanReopen()
    {
        var (vm, sp) = CreateFileListViewModel(ViewMode.Grid);
        await using var _ = sp;
        using var __ = vm;

        var beforeOpenCount = 0;
        var status = new WorkspaceStatusBarView(vm)
        {
            OnBeforeOpenPopup = () => beforeOpenCount++
        };

        // 1. Open popup in Grid
        var gridRoot = BuildNode(status);
        var optsBtn = FindByTitle(gridRoot, DisplayOptionsTitle);
        Assert.NotNull(optsBtn);
        optsBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.True(status.HasOpenPopup);
        Assert.Equal(1, beforeOpenCount);
        Assert.Contains("ws-display-popup", Inspect(BuildNode(status)).Classes);

        // 2. Switch to Gallery: popup auto-closes immediately, PropsEqual detects in-place mode change, button & popup hidden
        vm.SetViewMode(ViewMode.Gallery);
        Assert.False(status.HasOpenPopup);

        var nextGallery = new WorkspaceStatusBarView(vm) { OnBeforeOpenPopup = () => beforeOpenCount++ };
        Assert.True(CanAdoptProps(status, nextGallery));
        Assert.False(PropsEqual(status, nextGallery));
        AdoptProps(status, nextGallery);
        Assert.True(PropsEqual(status, nextGallery));

        var galleryRoot = BuildNode(status);
        Assert.Null(FindByTitle(galleryRoot, DisplayOptionsTitle));
        var gallerySnap = Inspect(galleryRoot);
        Assert.DoesNotContain("ws-display-popup", gallerySnap.Classes);
        Assert.DoesNotContain("缩略图大小", gallerySnap.Texts);
        Assert.False(status.HasOpenPopup);
        Assert.False(status.TryHandleTriggerClick(new global::AwAUI.Point(0, 0)));
        Assert.False(status.HasOpenPopup);
        Assert.Equal(1, beforeOpenCount);

        // 3. Switch back to Grid: stays closed with resting ghost trigger, and clicking cleanly reopens popup
        vm.SetViewMode(ViewMode.Grid);
        var nextGrid = new WorkspaceStatusBarView(vm) { OnBeforeOpenPopup = () => beforeOpenCount++ };
        Assert.False(PropsEqual(status, nextGrid));
        AdoptProps(status, nextGrid);
        Assert.True(PropsEqual(status, nextGrid));
        Assert.False(status.HasOpenPopup);

        var gridAgainRoot = BuildNode(status);
        var reopenedBtn = FindByTitle(gridAgainRoot, DisplayOptionsTitle);
        Assert.NotNull(reopenedBtn);
        Assert.Contains("ghost", reopenedBtn!.Class.Text ?? "");
        Assert.DoesNotContain("secondary", reopenedBtn.Class.Text ?? "");
        Assert.DoesNotContain("ws-display-popup", Inspect(gridAgainRoot).Classes);

        reopenedBtn.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.Equal(2, beforeOpenCount);
        Assert.True(status.HasOpenPopup);
        var reopenedOpenRoot = BuildNode(status);
        Assert.Contains("ws-display-popup", Inspect(reopenedOpenRoot).Classes);
        Assert.Contains("secondary", FindByTitle(reopenedOpenRoot, DisplayOptionsTitle)!.Class.Text ?? "");
    }

    [Theory]
    [InlineData(ViewMode.Gallery)]
    [InlineData(ViewMode.List)]
    [InlineData(ViewMode.Tree)]
    [InlineData(ViewMode.Column)]
    public async Task NonGridModes_HideDisplayButton_AndDismissOpenPopupAcrossSameOrAdoptedFileList(ViewMode nonGridMode)
    {
        var (gridVm, gridSp) = CreateFileListViewModel(ViewMode.Grid);
        var (otherVm, otherSp) = CreateFileListViewModel(nonGridMode);
        await using var _ = gridSp;
        await using var __ = otherSp;
        using var ___ = gridVm;
        using var ____ = otherVm;

        // Direct build in non-Grid mode never renders display button or popup
        var directBar = new WorkspaceStatusBarView(otherVm);
        var directRoot = BuildNode(directBar);
        Assert.Null(FindByTitle(directRoot, DisplayOptionsTitle));
        Assert.DoesNotContain("ws-display-popup", Inspect(directRoot).Classes);
        Assert.False(directBar.HasOpenPopup);

        // Open popup in Grid, then switch via AdoptProps to a different FileListViewModel in nonGridMode (tab switch)
        var status = new WorkspaceStatusBarView(gridVm);
        var gridBtn = FindByTitle(BuildNode(status), DisplayOptionsTitle);
        Assert.NotNull(gridBtn);
        gridBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.True(status.HasOpenPopup);

        var nextOther = new WorkspaceStatusBarView(otherVm);
        Assert.False(PropsEqual(status, nextOther));
        AdoptProps(status, nextOther);
        Assert.False(status.HasOpenPopup);

        var switchedRoot = BuildNode(status);
        Assert.Null(FindByTitle(switchedRoot, DisplayOptionsTitle));
        Assert.DoesNotContain("ws-display-popup", Inspect(switchedRoot).Classes);

        // Adopting back to Grid keeps popup closed until user clicks again
        AdoptProps(status, new WorkspaceStatusBarView(gridVm));
        Assert.False(status.HasOpenPopup);
        var backGridRoot = BuildNode(status);
        var backBtn = FindByTitle(backGridRoot, DisplayOptionsTitle);
        Assert.NotNull(backBtn);
        Assert.Contains("ghost", backBtn!.Class.Text ?? "");
        Assert.DoesNotContain("ws-display-popup", Inspect(backGridRoot).Classes);

        backBtn.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.True(status.HasOpenPopup);
        Assert.Contains("ws-display-popup", Inspect(BuildNode(status)).Classes);
    }

    [Fact]
    public async Task StaleDisplayButtonClick_AfterLeavingGrid_DoesNotReopenOrLeakState()
    {
        var (vm, sp) = CreateFileListViewModel(ViewMode.Grid);
        await using var _ = sp;
        using var __ = vm;

        var beforeOpenCount = 0;
        var status = new WorkspaceStatusBarView(vm)
        {
            OnBeforeOpenPopup = () => beforeOpenCount++
        };

        var staleOptsBtn = FindByTitle(BuildNode(status), DisplayOptionsTitle);
        Assert.NotNull(staleOptsBtn);

        vm.SetViewMode(ViewMode.Gallery);
        AdoptProps(status, new WorkspaceStatusBarView(vm) { OnBeforeOpenPopup = () => beforeOpenCount++ });
        BuildNode(status);

        // Invoking a stale click callback captured before mode switch must not open popup or fire OnBeforeOpenPopup
        staleOptsBtn!.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.False(status.HasOpenPopup);
        Assert.Equal(0, beforeOpenCount);
        Assert.DoesNotContain("ws-display-popup", Inspect(BuildNode(status)).Classes);

        // Returning to Grid still starts closed
        vm.SetViewMode(ViewMode.Grid);
        AdoptProps(status, new WorkspaceStatusBarView(vm) { OnBeforeOpenPopup = () => beforeOpenCount++ });
        Assert.False(status.HasOpenPopup);
        Assert.DoesNotContain("ws-display-popup", Inspect(BuildNode(status)).Classes);
    }
}
