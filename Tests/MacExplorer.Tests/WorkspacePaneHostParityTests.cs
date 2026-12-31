using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class WorkspacePaneHostParityTests
{
    private sealed class InMemoryFileService : IFileService
    {
        private readonly Dictionary<string, List<FileSystemEntry>> _directories = new(StringComparer.Ordinal);
        private readonly string _homeDirectory;
        private readonly string _trashDirectory;

        public InMemoryFileService(string homeDirectory, string trashDirectory)
        {
            _homeDirectory = homeDirectory;
            _trashDirectory = trashDirectory;
        }

        public string HomeDirectory => _homeDirectory;
        public string RootDirectory => "/";
        public string TrashDirectory => _trashDirectory;

        public void AddDirectory(string path, params (string Name, bool IsDirectory, long Size)[] entries)
        {
            var normalized = Normalize(path);
            var list = new List<FileSystemEntry>(entries.Length);
            foreach (var (name, isDir, size) in entries)
            {
                var fullPath = CombinePath(normalized, name);
                list.Add(new FileSystemEntry
                {
                    Name = name,
                    FullPath = fullPath,
                    IsDirectory = isDir,
                    Size = isDir ? 0 : size,
                    Extension = isDir ? string.Empty : System.IO.Path.GetExtension(name),
                    Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    LastModified = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
                    IsWritable = true
                });
            }
            _directories[normalized] = list;
        }

        private static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path == "/") return "/";
            return path.TrimEnd('/');
        }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            var key = Normalize(path);
            IReadOnlyList<FileSystemEntry> result = _directories.TryGetValue(key, out var list)
                ? list.ToArray()
                : [];
            return Task.FromResult(result);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var items = await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
            if (items.Count > 0)
                yield return items;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            var key = Normalize(path);
            if (_directories.ContainsKey(key))
            {
                var name = key == "/" ? "/" : key[(key.LastIndexOf('/') + 1)..];
                return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
                {
                    Name = name,
                    FullPath = key,
                    IsDirectory = true,
                    IsWritable = true
                });
            }

            var parent = GetParentPath(key);
            if (_directories.TryGetValue(Normalize(parent), out var list))
            {
                var found = list.FirstOrDefault(e => string.Equals(Normalize(e.FullPath), key, StringComparison.Ordinal));
                return Task.FromResult(found);
            }
            return Task.FromResult<FileSystemEntry?>(null);
        }

        public Task<bool> ExistsAsync(string path)
        {
            var key = Normalize(path);
            if (_directories.ContainsKey(key)) return Task.FromResult(true);
            var parent = Normalize(GetParentPath(key));
            var exists = _directories.TryGetValue(parent, out var list)
                && list.Any(e => string.Equals(Normalize(e.FullPath), key, StringComparison.Ordinal));
            return Task.FromResult(exists);
        }

        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;

        public string GetParentPath(string path)
        {
            var normalized = Normalize(path);
            if (normalized == "/") return "/";
            var idx = normalized.LastIndexOf('/');
            return idx <= 0 ? "/" : normalized[..idx];
        }

        public string CombinePath(string directory, string name)
        {
            var normalized = Normalize(directory);
            return normalized == "/" ? "/" + name : normalized + "/" + name;
        }

        public IReadOnlyList<string> GetVolumes() => ["/"];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopDirectoryChangeNotifier : IDirectoryChangeNotifier
    {
        public void NotifyChanged(string[] directoryPaths, FileListViewModel? excludeVm = null) { }
        public void SuppressRefresh(string[] directoryPaths, TimeSpan duration) { }
        public void Subscribe(FileListViewModel vm) { }
        public void Unsubscribe(FileListViewModel vm) { }
    }

    private sealed class ShellTestFixture : IDisposable
    {
        private readonly FeatureAccessService? _previousAccess;
        private readonly FeatureAccessService _testAccess;
        private readonly string _tempRoot;
        public string HomePath { get; }
        public string AlphaPath { get; }
        public string AlphaSubPath { get; }
        public string BetaPath { get; }
        public string GammaPath { get; }
        public string DeltaPath { get; }
        public InMemoryFileService Files { get; }
        public ServiceProvider Services { get; }
        public IServiceScope RootScope { get; }
        public MainWindowViewModel Vm { get; }
        public MainShellView Shell { get; }

        public ShellTestFixture(Func<ShellTestFixture, string>? initialPathSelector = null)
        {
            _previousAccess = FeatureAccess.Current;
            _testAccess = new FeatureAccessService(subscription: null, store: null, enabled: false);
            FeatureAccess.Current = _testAccess;
            WorkspacePaneGrid.ClearSavedWeightsForTests();

            _tempRoot = Path.Combine(Path.GetTempPath(), $"fkfinder-pane-parity-{Guid.NewGuid():N}");
            HomePath = Path.Combine(_tempRoot, "home");
            AlphaPath = Path.Combine(_tempRoot, "alpha");
            AlphaSubPath = Path.Combine(AlphaPath, "sub");
            BetaPath = Path.Combine(_tempRoot, "beta");
            GammaPath = Path.Combine(_tempRoot, "gamma");
            DeltaPath = Path.Combine(_tempRoot, "delta");
            var trashPath = Path.Combine(_tempRoot, ".Trash");

            Directory.CreateDirectory(HomePath);
            Directory.CreateDirectory(AlphaSubPath);
            Directory.CreateDirectory(BetaPath);
            Directory.CreateDirectory(GammaPath);
            Directory.CreateDirectory(DeltaPath);
            Directory.CreateDirectory(trashPath);

            Files = new InMemoryFileService(HomePath, trashPath);
            Files.AddDirectory(HomePath, ("home-readme.txt", false, 42));
            Files.AddDirectory(AlphaPath, ("alpha-one.txt", false, 128), ("alpha-two.md", false, 256), ("sub", true, 0));
            Files.AddDirectory(AlphaSubPath, ("alpha-sub-file.cs", false, 64));
            Files.AddDirectory(BetaPath, ("beta-report.pdf", false, 1024), ("beta-notes.txt", false, 96));
            Files.AddDirectory(GammaPath, ("gamma-image.png", false, 2048), ("gamma-log.txt", false, 512));
            Files.AddDirectory(DeltaPath, ("delta-archive.zip", false, 4096), ("delta-spec.md", false, 300));

            var initialPath = initialPathSelector?.Invoke(this) ?? AlphaPath;

            var sc = new ServiceCollection();
            sc.AddSingleton<IFileService>(Files);
            sc.AddSingleton<IDirectoryChangeNotifier>(new NoopDirectoryChangeNotifier());
            sc.AddScoped<NavigationViewModel>(sp => new NavigationViewModel(sp.GetRequiredService<IFileService>()));
            sc.AddScoped<FileOpsViewModel>(sp => new FileOpsViewModel(
                fileService: sp.GetRequiredService<IFileService>(),
                directoryChangeNotifier: sp.GetRequiredService<IDirectoryChangeNotifier>()));
            sc.AddScoped<SearchViewModel>(_ => new SearchViewModel());
            sc.AddScoped<ArchiveViewModel>(_ => new ArchiveViewModel());
            sc.AddScoped<AiViewModel>(_ => new AiViewModel(isAnalysisSupported: false));
            sc.AddScoped<PinnedFoldersViewModel>(_ => new PinnedFoldersViewModel());
            sc.AddScoped<SortFilterViewModel>(_ => new SortFilterViewModel());
            sc.AddScoped<FileListViewModel>(sp => new FileListViewModel(
                sp.GetRequiredService<NavigationViewModel>(),
                sp.GetRequiredService<FileOpsViewModel>(),
                sp.GetRequiredService<SearchViewModel>(),
                sp.GetRequiredService<ArchiveViewModel>(),
                sp.GetRequiredService<AiViewModel>(),
                sp.GetRequiredService<PinnedFoldersViewModel>(),
                sp.GetRequiredService<SortFilterViewModel>(),
                sp.GetRequiredService<IFileService>(),
                directoryChangeNotifier: sp.GetRequiredService<IDirectoryChangeNotifier>()));
            sc.AddScoped<MainWindowViewModel>();
            Services = sc.BuildServiceProvider();

            RootScope = Services.CreateScope();
            Vm = RootScope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
            Shell = new MainShellView(
                Vm,
                Services,
                captureDir: null,
                verifyInteractions: false,
                realTestIpcDir: null,
                initialPath: initialPath,
                initialReveal: false,
                allowSessionRestore: false,
                explicitSession: null);
        }

        public async Task<ExplorerTabViewModel> AddDirectoryTabAsync(string path, bool select = false)
        {
            var scope = Services.CreateScope();
            var list = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
            await list.NavigateToAsync(path);
            var tab = Vm.AddTab(list, select: select);
            _extraScopes.Add(scope);
            return tab;
        }

        private readonly List<IServiceScope> _extraScopes = [];

        public void Dispose()
        {
            Shell.DisposeSessionForTests();
            foreach (var scope in _extraScopes)
                scope.Dispose();
            RootScope.Dispose();
            Services.Dispose();
            FeatureAccess.Current = _previousAccess;
            _testAccess.Dispose();
            WorkspacePaneGrid.ClearSavedWeightsForTests();
            try
            {
                if (Directory.Exists(_tempRoot))
                    Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }
    }

    private static IEnumerable<Node> Walk(Node node, bool expandPaneGrid = false)
    {
        yield return node;
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var nested in Walk(child, expandPaneGrid))
                    yield return nested;
            }
        }
        else if (node is AwBackdropGlassSurface glass && glass.Child != null)
        {
            foreach (var nested in Walk(glass.Child, expandPaneGrid))
                yield return nested;
        }
        else if (expandPaneGrid && node is WorkspacePaneGrid grid)
        {
            foreach (var nested in Walk(grid.BuildForTests(), expandPaneGrid: false))
                yield return nested;
        }
    }

    private static WorkspacePaneGrid FindPaneGrid(Node shellTree)
        => Assert.Single(Walk(shellTree).OfType<WorkspacePaneGrid>());

    private static List<Div> FindPaneHosts(Node expandedGridTree)
        => Walk(expandedGridTree)
            .OfType<Div>()
            .Where(d => (d.Attributes["data-pane-index"] != null))
            .ToList();

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    private static T GetNonPublicField<T>(object target, string fieldName)
        => (T)target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void SetNonPublicField(object target, string fieldName, object? value)
        => target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static PointerEvent MakePointerEvent(PointerButtons button)
    {
        var evt = new PointerEvent("pointerdown");
        var type = evt.GetType();
        while (type != null)
        {
            var field = type.GetField("<Button>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null) { field.SetValue(evt, button); return evt; }
            type = type.BaseType;
        }
        evt.GetType().GetProperty("Button", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(evt, button);
        return evt;
    }

    [Fact]
    public async Task SplitTwoColumns_BuildsDistinctRealPaneFileLists_AndNoPlaceholders()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var tab1 = fixture.Vm.Tabs[0];
        var tab2 = await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.TwoColumns));
        Assert.Equal(PaneLayout.TwoColumns, fixture.Vm.PaneLayout);
        Assert.Equal(2, fixture.Vm.VisiblePanes.Count);

        var tree = fixture.Shell.BuildForTests();
        var paneGrid = FindPaneGrid(tree);
        Assert.Equal(PaneLayout.TwoColumns, paneGrid.FullLayout);
        Assert.Equal(2, paneGrid.Panes.Count);
        Assert.Equal(0, paneGrid.ActiveIndex);

        var expandedGrid = paneGrid.BuildForTests();
        var hosts = FindPaneHosts(expandedGrid);
        Assert.Equal(2, hosts.Count);

        // No placeholder Home/Disks/Settings pages injected for directory split panes.
        Assert.DoesNotContain(Walk(expandedGrid), n => n is HomeDashboardView or DiskManagementView or AwSettingsView);

        // Each pane renders its own real FileListViewModel, path, entries, and stable unique keys.
        var fileLists = Walk(expandedGrid).OfType<FastFileListView>().ToList();
        Assert.Equal(2, fileLists.Count);
        Assert.NotEqual(fileLists[0].Key, fileLists[1].Key);
        Assert.Equal($"fl:{tab1.Id:N}", fileLists[0].Key);
        Assert.Equal($"fl:{tab2.Id:N}", fileLists[1].Key);

        Assert.Equal(fixture.AlphaPath, fileLists[0].CurrentDirectoryPath);
        Assert.Equal(fixture.BetaPath, fileLists[1].CurrentDirectoryPath);
        Assert.Contains(fileLists[0].Entries, e => e.Name == "alpha-one.txt");
        Assert.Contains(fileLists[0].Entries, e => e.Name == "alpha-two.md");
        Assert.DoesNotContain(fileLists[0].Entries, e => e.Name == "beta-report.pdf");
        Assert.Contains(fileLists[1].Entries, e => e.Name == "beta-report.pdf");
        Assert.Contains(fileLists[1].Entries, e => e.Name == "beta-notes.txt");
        Assert.DoesNotContain(fileLists[1].Entries, e => e.Name == "alpha-one.txt");

        // Breadcrumbs, toolbars, headers, and status bars are also distinct per pane.
        var breadcrumbs = Walk(expandedGrid).OfType<BreadcrumbBarView>().ToList();
        Assert.Equal(2, breadcrumbs.Count);
        Assert.NotEqual(breadcrumbs[0].Key, breadcrumbs[1].Key);
        Assert.Same(tab1.FileList, breadcrumbs[0].ViewModel);
        Assert.Same(tab2.FileList, breadcrumbs[1].ViewModel);

        var toolbars = Walk(expandedGrid).OfType<FinderToolbarView>().ToList();
        Assert.Equal(2, toolbars.Count);
        Assert.NotEqual(toolbars[0].Key, toolbars[1].Key);
        Assert.Same(tab1.FileList, toolbars[0].ViewModel);
        Assert.Same(tab2.FileList, toolbars[1].ViewModel);

        // Active vs inactive pane state & dimming overlay.
        Assert.Equal("true", hosts[0].Attributes["data-pane-active"]);
        Assert.Equal("false", hosts[1].Attributes["data-pane-active"]);
        Assert.True(fileLists[0].IsPaneFocused);
        Assert.False(fileLists[1].IsPaneFocused);
        Assert.DoesNotContain(Walk(hosts[0]).OfType<Div>(), d => d.Class.Text == "workspace-inactive-overlay");
        Assert.Contains(Walk(hosts[1]).OfType<Div>(), d => d.Class.Text == "workspace-inactive-overlay");
    }

    [Fact]
    public async Task ClickingInactivePane_AndPerPaneCallbacks_ActivateTargetPane_AndRouteIndependently()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var tab1 = fixture.Vm.Tabs[0];
        var tab2 = await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.TwoColumns));

        // 1. Clicking pane 1 activates real VM pane (SelectedTab, ActivePaneSlotIndex, FileList).
        var grid1 = FindPaneGrid(fixture.Shell.BuildForTests());
        var hosts1 = FindPaneHosts(grid1.BuildForTests());
        hosts1[1].OnPointerDown?.Invoke(null!);

        Assert.Same(tab2, fixture.Vm.SelectedTab);
        Assert.Equal(1, fixture.Vm.ActivePaneSlotIndex);
        Assert.Same(tab2.FileList, fixture.Vm.FileList);
        Assert.Equal(1, fixture.Shell.ActivePaneIndexForSession);

        var grid2 = FindPaneGrid(fixture.Shell.BuildForTests());
        Assert.Equal(1, grid2.ActiveIndex);
        var expanded2 = grid2.BuildForTests();
        var hosts2 = FindPaneHosts(expanded2);
        var lists2 = Walk(expanded2).OfType<FastFileListView>().ToList();
        Assert.Equal("false", hosts2[0].Attributes["data-pane-active"]);
        Assert.Equal("true", hosts2[1].Attributes["data-pane-active"]);
        Assert.False(lists2[0].IsPaneFocused);
        Assert.True(lists2[1].IsPaneFocused);

        // 2. Selecting a file in inactive pane 0 activates pane 0 and only mutates pane 0's selection.
        var alphaEntry = tab1.FileList.Entries.First(e => e.Name == "alpha-one.txt");
        lists2[0].OnSelect?.Invoke(alphaEntry, false);

        Assert.Same(tab1, fixture.Vm.SelectedTab);
        Assert.Equal(0, fixture.Vm.ActivePaneSlotIndex);
        Assert.Single(tab1.FileList.SelectedEntries);
        Assert.Equal(alphaEntry.FullPath, tab1.FileList.SelectedEntries[0].FullPath);
        Assert.Empty(tab2.FileList.SelectedEntries);

        // 3. Changing view mode from inactive pane 1's toolbar activates pane 1 and only changes pane 1's ViewMode.
        var expanded3 = FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests();
        var toolbars3 = Walk(expanded3).OfType<FinderToolbarView>().ToList();
        Assert.Same(tab1.FileList, toolbars3[0].ViewModel);
        Assert.Same(tab2.FileList, toolbars3[1].ViewModel);

        toolbars3[1].OnViewModeChanged?.Invoke(ViewMode.Grid);

        Assert.Same(tab2, fixture.Vm.SelectedTab);
        Assert.Equal(1, fixture.Vm.ActivePaneSlotIndex);
        Assert.Equal(ViewMode.List, tab1.FileList.ViewMode);
        Assert.Equal(ViewMode.Grid, tab2.FileList.ViewMode);

        // 4. Navigating from inactive pane 0's breadcrumb activates pane 0 and navigates ONLY pane 0.
        var expanded4 = FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests();
        var breadcrumbs4 = Walk(expanded4).OfType<BreadcrumbBarView>().ToList();
        breadcrumbs4[0].OnNavigate?.Invoke(fixture.AlphaSubPath);
        await WaitUntilAsync(() => string.Equals(tab1.FileList.CurrentPath, fixture.AlphaSubPath, StringComparison.Ordinal));

        Assert.Same(tab1, fixture.Vm.SelectedTab);
        Assert.Equal(fixture.AlphaSubPath, tab1.FileList.CurrentPath);
        Assert.Equal(fixture.BetaPath, tab2.FileList.CurrentPath);
    }

    [Theory]
    [InlineData(PaneLayout.TwoColumns, 2, 1, 2, 1, 0)]
    [InlineData(PaneLayout.TwoRows, 2, 2, 1, 0, 1)]
    [InlineData(PaneLayout.ThreeColumns, 3, 1, 3, 2, 0)]
    [InlineData(PaneLayout.ThreeRows, 3, 3, 1, 0, 2)]
    [InlineData(PaneLayout.MainLeftTwoRowsRight, 3, 2, 2, 1, 1)]
    [InlineData(PaneLayout.MainRightTwoRowsLeft, 3, 2, 2, 1, 1)]
    [InlineData(PaneLayout.FourGrid, 4, 2, 2, 2, 1)]
    [InlineData(PaneLayout.FourColumns, 4, 1, 4, 3, 0)]
    [InlineData(PaneLayout.FourRows, 4, 4, 1, 0, 3)]
    [InlineData(PaneLayout.MainLeftThreeRowsRight, 4, 3, 2, 1, 2)]
    [InlineData(PaneLayout.MainRightThreeRowsLeft, 4, 3, 2, 1, 2)]
    public async Task AllSplitLayouts_MapWithoutLoss_AndRenderExactRealPanesAndSplitters(
        PaneLayout layout,
        int expectedPanes,
        int expectedRows,
        int expectedCols,
        int expectedColSplitters,
        int expectedRowSplitters)
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);
        await fixture.AddDirectoryTabAsync(fixture.GammaPath, select: false);
        await fixture.AddDirectoryTabAsync(fixture.DeltaPath, select: false);

        Assert.True(fixture.Shell.ApplyPaneLayout(layout));
        Assert.Equal(layout, fixture.Vm.PaneLayout);
        Assert.Equal(layout, fixture.Shell.CurrentPaneLayout);
        Assert.Equal(expectedPanes, fixture.Vm.VisiblePanes.Count);

        var paneGrid = FindPaneGrid(fixture.Shell.BuildForTests());
        Assert.Equal(layout, paneGrid.FullLayout);
        Assert.Equal(layout, paneGrid.EffectiveLayout);

        var expanded = Assert.IsType<Div>(paneGrid.BuildForTests());
        Assert.Equal(layout.ToString(), expanded.Attributes["data-pane-layout"]);
        Assert.Equal(expectedPanes.ToString(), expanded.Attributes["data-pane-count"]);
        Assert.Equal(expectedRows.ToString(), expanded.Attributes["data-pane-rows"]);
        Assert.Equal(expectedCols.ToString(), expanded.Attributes["data-pane-cols"]);

        var allDivs = Walk(expanded).OfType<Div>().ToList();
        var colSplitters = allDivs.Count(d => d.Attributes["data-splitter"] == "column");
        var rowSplitters = allDivs.Count(d => d.Attributes["data-splitter"] == "row");
        Assert.Equal(expectedColSplitters, colSplitters);
        Assert.Equal(expectedRowSplitters, rowSplitters);

        var fileLists = Walk(expanded).OfType<FastFileListView>().ToList();
        Assert.Equal(expectedPanes, fileLists.Count);
        Assert.Equal(expectedPanes, fileLists.Select(f => f.CurrentDirectoryPath).Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(expectedPanes, fileLists.Select(f => f.Key).Distinct().Count());
    }

    [Fact]
    public async Task AsymmetricLayouts_PlaceMainPaneOnCorrectSide_AndPersistSplitterWeightsPerGroup()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);
        await fixture.AddDirectoryTabAsync(fixture.GammaPath, select: false);

        // MainRightTwoRowsLeft: slot 0 (AlphaPath) is full-height main pane on RIGHT (weight 2),
        // slots 1 & 2 (BetaPath, GammaPath) are stacked on LEFT (weight 1).
        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.MainRightTwoRowsLeft));
        var group = fixture.Vm.SelectedTab?.Group;
        Assert.NotNull(group);

        var gridRight = FindPaneGrid(fixture.Shell.BuildForTests());
        Assert.Same(group, gridRight.Group);
        var expandedRight = gridRight.BuildForTests();
        var asymRow = Assert.Single(Walk(expandedRight).OfType<Div>(), d => (d.Attributes["data-main-side"] != null));
        Assert.Equal("right", asymRow.Attributes["data-main-side"]);
        Assert.Equal(3, asymRow.Children.Count);

        // Left child is the secondary stack (beta + gamma); right child is main pane (alpha, weight 2).
        var leftStackPaths = Walk(asymRow.Children[0]).OfType<FastFileListView>().Select(f => f.CurrentDirectoryPath).ToArray();
        var rightMainPath = Assert.Single(Walk(asymRow.Children[2]).OfType<FastFileListView>()).CurrentDirectoryPath;
        Assert.Equal([fixture.BetaPath, fixture.GammaPath], leftStackPaths);
        Assert.Equal(fixture.AlphaPath, rightMainPath);
        Assert.Equal("2", ((Div)asymRow.Children[2]).Attributes["data-pane-weight"]);

        // Dragging column and row splitters persists into group.PaneWeights[layout].
        gridRight.ApplySplitterDeltaForTests(isRow: false, firstIndex: 0, deltaPx: 120f, usableSize: 900f);
        gridRight.ApplySplitterDeltaForTests(isRow: true, firstIndex: 0, deltaPx: -80f, usableSize: 600f);

        Assert.True(group!.PaneWeights.TryGetValue(PaneLayout.MainRightTwoRowsLeft, out var saved));
        Assert.Equal(2, saved.Columns.Length);
        Assert.Equal(2, saved.Rows.Length);
        Assert.True(saved.Columns[0] > 1.0);
        Assert.True(saved.Columns[1] < 2.0);
        Assert.True(saved.Rows[0] < 1.0);
        Assert.True(saved.Rows[1] > 1.0);

        // Switch to another layout and back; persisted ratios are restored for the group.
        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.ThreeColumns));
        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.MainRightTwoRowsLeft));
        var restoredGrid = FindPaneGrid(fixture.Shell.BuildForTests());
        var (restoredRows, restoredCols) = restoredGrid.GetCurrentWeightsForTests(PaneLayout.MainRightTwoRowsLeft);
        Assert.Equal(saved.Columns[0], restoredCols[0], precision: 4);
        Assert.Equal(saved.Rows[0], restoredRows[0], precision: 4);
    }

    [Fact]
    public async Task PaneLayoutPopupView_HighlightsAndSelectsExact12Layouts()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);
        await fixture.AddDirectoryTabAsync(fixture.GammaPath, select: false);
        await fixture.AddDirectoryTabAsync(fixture.DeltaPath, select: false);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.ThreeColumns));

        var popup = new PaneLayoutPopupView
        {
            ActiveLayout = fixture.Shell.CurrentPaneLayoutMode,
            ActiveFullLayout = fixture.Vm.PaneLayout,
            OnSelectFullLayout = layout => fixture.Shell.ApplyPaneLayout(layout)
        };

        var popupTree = popup.BuildForTests();
        var choices = Walk(popupTree)
            .OfType<Div>()
            .Where(d => (d.Attributes["data-pane-layout"] != null))
            .ToList();

        Assert.Equal(12, choices.Count);
        var selectedButtons = choices.Where(c => c.Attributes["data-selected"] == "true").ToList();
        Assert.Single(selectedButtons);
        Assert.Equal(nameof(PaneLayout.ThreeColumns), selectedButtons[0].Attributes["data-pane-layout"]);

        // Clicking distinct 3-pane and 4-pane choices must apply the EXACT PaneLayout without collapsing to ThreePanes.
        foreach (var target in new[]
                 {
                     PaneLayout.ThreeRows,
                     PaneLayout.MainLeftTwoRowsRight,
                     PaneLayout.MainRightTwoRowsLeft,
                     PaneLayout.FourGrid,
                     PaneLayout.TwoRows
                 })
        {
            var btn = Assert.Single(choices, c => c.Attributes["data-pane-layout"] == target.ToString());
            btn.OnClick?.Invoke(null!);
            Assert.Equal(target, fixture.Vm.PaneLayout);
            Assert.Equal(target, FindPaneGrid(fixture.Shell.BuildForTests()).FullLayout);
        }
    }

    [Fact]
    public async Task ApplyPaneLayout_AutoCreatesRealTabsWhenWindowHasSingleTab()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        Assert.Single(fixture.Vm.Tabs);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.ThreeColumns));

        Assert.Equal(3, fixture.Vm.Tabs.Count);
        Assert.Equal(3, fixture.Vm.VisiblePanes.Count);
        Assert.Equal(PaneLayout.ThreeColumns, fixture.Vm.PaneLayout);

        await WaitUntilAsync(() => fixture.Vm.Tabs.All(t => t.FileList.Entries.Count > 0));

        var paneGrid = FindPaneGrid(fixture.Shell.BuildForTests());
        Assert.Equal(3, paneGrid.Panes.Count);
        var expanded = paneGrid.BuildForTests();
        var hosts = FindPaneHosts(expanded);
        Assert.Equal(3, hosts.Count);
        Assert.Equal(3, hosts.Select(h => h.Attributes["data-pane-key"]).Distinct(StringComparer.Ordinal).Count());
        var fileLists = Walk(expanded).OfType<FastFileListView>().ToList();
        Assert.Equal(3, fileLists.Count);
        Assert.All(fileLists, fl => Assert.Equal(fixture.AlphaPath, fl.CurrentDirectoryPath));
    }

    [Fact]
    public async Task GalleryEscape_ExitsGalleryToGrid_OnlyForTargetPane()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var tab1 = fixture.Vm.Tabs[0];
        var tab2 = await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.TwoColumns));
        tab2.FileList.SetViewMode(ViewMode.Gallery);

        var expanded = FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests();
        var gallery = Assert.Single(Walk(expanded).OfType<FileGalleryView>());
        Assert.NotNull(gallery.OnRequestExit);

        Assert.True(gallery.DispatchKey("Escape"));

        Assert.Same(tab2, fixture.Vm.SelectedTab);
        Assert.Equal(ViewMode.Grid, tab2.FileList.ViewMode);
        Assert.Equal(ViewMode.List, tab1.FileList.ViewMode);
    }

    [Fact]
    public async Task InfoPanel_LivePreviewAndOcclusion_WirePerPaneActive_Gallery_AndOverlays()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var tab1 = fixture.Vm.Tabs[0];
        var tab2 = await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);

        tab1.FileList.IsInfoPanelVisible = true;
        tab2.FileList.IsInfoPanelVisible = true;
        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.TwoColumns));

        // Opening split view closes preview panels by default.
        Assert.False(tab1.FileList.IsInfoPanelVisible);
        Assert.False(tab2.FileList.IsInfoPanelVisible);
        Assert.Empty(Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>());

        // Re-opening info panels inside split view wires live preview & occlusion per pane.
        tab1.FileList.IsInfoPanelVisible = true;
        tab2.FileList.IsInfoPanelVisible = true;

        // 1. Active pane 0 has live preview enabled; inactive pane 1 has live preview disabled; neither occluded.
        var panels1 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.Equal(2, panels1.Count);
        Assert.True(GetNonPublicField<bool>(panels1[0], "_livePreviewEnabled"));
        Assert.False(GetNonPublicField<bool>(panels1[1], "_livePreviewEnabled"));
        Assert.False(GetNonPublicField<bool>(panels1[0], "_explicitOccluded"));
        Assert.False(GetNonPublicField<bool>(panels1[1], "_explicitOccluded"));

        // 2. Activating pane 1 flips live preview enabled from pane 0 to pane 1.
        Assert.True(fixture.Shell.ActivatePaneTab(tab2));
        var panels2 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.False(GetNonPublicField<bool>(panels2[0], "_livePreviewEnabled"));
        Assert.True(GetNonPublicField<bool>(panels2[1], "_livePreviewEnabled"));

        // 3. Entering Gallery mode on active pane 1 disables InfoPanel live preview for pane 1.
        tab2.FileList.SetViewMode(ViewMode.Gallery);
        var panels3 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.False(GetNonPublicField<bool>(panels3[1], "_livePreviewEnabled"));

        // Leaving Gallery re-enables InfoPanel live preview on active pane 1.
        tab2.FileList.SetViewMode(ViewMode.List);
        var panels4 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.True(GetNonPublicField<bool>(panels4[1], "_livePreviewEnabled"));

        // 4. Opening a shell overlay occludes InfoPanel native previews; closing clears occlusion.
        SetNonPublicField(fixture.Shell, "_showGlobalSearch", true);
        var panels5 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.True(GetNonPublicField<bool>(panels5[1], "_explicitOccluded"));

        SetNonPublicField(fixture.Shell, "_showGlobalSearch", false);
        var panels6 = Walk(FindPaneGrid(fixture.Shell.BuildForTests()).BuildForTests()).OfType<InfoPanelView>().ToList();
        Assert.False(GetNonPublicField<bool>(panels6[1], "_explicitOccluded"));
    }

    [Fact]
    public async Task SplitPanes_MouseSideButtons_NavigateOnlyActivePane()
    {
        using var fixture = new ShellTestFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var tab1 = fixture.Vm.Tabs[0];
        var tab2 = await fixture.AddDirectoryTabAsync(fixture.BetaPath, select: false);
        await tab1.FileList.NavigateToAsync(fixture.AlphaSubPath);
        Assert.True(tab1.FileList.CanGoBack);

        Assert.True(fixture.Shell.ApplyPaneLayout(PaneLayout.TwoColumns));
        Assert.Same(tab1, fixture.Vm.SelectedTab);

        var x1 = MakePointerEvent(PointerButtons.X1);
        Assert.True(fixture.Shell.HandleRootPreviewPointerDown(x1));
        await WaitUntilAsync(() => string.Equals(tab1.FileList.CurrentPath, fixture.AlphaPath, StringComparison.Ordinal));
        Assert.Equal(fixture.AlphaPath, tab1.FileList.CurrentPath);
        Assert.Equal(fixture.BetaPath, tab2.FileList.CurrentPath);

        var x2 = MakePointerEvent(PointerButtons.X2);
        Assert.True(fixture.Shell.HandleRootPreviewPointerDown(x2));
        await WaitUntilAsync(() => string.Equals(tab1.FileList.CurrentPath, fixture.AlphaSubPath, StringComparison.Ordinal));
        Assert.Equal(fixture.AlphaSubPath, tab1.FileList.CurrentPath);
        Assert.Equal(fixture.BetaPath, tab2.FileList.CurrentPath);
    }
}
