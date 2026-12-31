using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsMaintenanceActionsParityTests
{
    private static string FakeRoot => Path.Combine(Path.GetPathRoot(Path.GetFullPath("."))!, "synthetic-settings-maintenance");

    [Fact]
    public void FolderSizeActions_UsePriorRealDirectory_AndRenderActualStats()
    {
        var service = new FakeFolderSize
        {
            Stats = new(true, 12, 3, Path.Combine(FakeRoot, "active"), 4)
        };
        var provider = new FakeProvider();
        provider.Add<IFolderSizeService>(service);
        var view = new AwSettingsView(null!, provider, static () => { }, initialSection: "display")
        {
            FolderSizeDirectoryProvider = () => Path.Combine(FakeRoot, "prior", "."),
            MaintenanceDirectoryExistsOverride = _ => true
        };

        var status = view.GetMaintenanceFolderSizeStatus();
        Assert.Equal(service.Stats.ActivePath, status.Tooltip);
        Assert.Contains("12", status.Text);
        Assert.Contains("3", status.Text);

        var row = view.BuildFolderSizeStatusRow();
        Click(FindByRole(row, "folder-size-recalculate"));
        Assert.Equal([Path.Combine(FakeRoot, "prior")], service.Recalculated);
        Click(FindByRole(row, "folder-size-clear-cache"));
        Assert.Equal(1, service.Cleared);

        service.Stats = new(true, 8, 0, null, 2);
        status = view.GetMaintenanceFolderSizeStatus();
        Assert.Null(status.Tooltip);
        Assert.Contains("8", status.Text);
        Assert.Contains("2", status.Text);

        view.FolderSizeDirectoryProvider = () => VirtualPath.AiPeople;
        Assert.False(view.RecalculateMaintenanceFolderSize());
        Assert.Single(service.Recalculated);
        view.FolderSizeDirectoryProvider = () => Path.Combine(FakeRoot, "missing");
        view.MaintenanceDirectoryExistsOverride = _ => false;
        Assert.False(view.RecalculateMaintenanceFolderSize());
        Assert.Single(service.Recalculated);

        service.Stats = new(false, 0, 0, null, 0);
        Assert.False(view.ClearMaintenanceFolderSizeCache());
        Assert.Equal(1, service.Cleared);
        Assert.Null(FindByRole(view.BuildFolderSizeStatusRow(), "folder-size-recalculate").OnClick);
    }

    [Fact]
    public async Task AuthorizedMultiPicker_NormalizesDeduplicatesAndSyncsExactlyOnce()
    {
        var settings = new MemorySettings();
        SearchIndexSettings.SetScope(settings, StartupIndexScope.Custom);
        SearchIndexSettings.SetEnabled(settings, true);
        var a = Path.Combine(FakeRoot, "a");
        var b = Path.Combine(FakeRoot, "b");
        var c = Path.Combine(FakeRoot, "c");
        var scope = new MemoryScope([a]);
        var provider = new FakeProvider();
        provider.Add<ISettingsService>(settings);
        provider.Add<IGlobalSearchScopeService>(scope);
        var batches = new List<string[]>();
        var coordinator = new AwSearchIndexSettingsCoordinator(provider, new AwSearchIndexBackendHooks
        {
            DirectoryExists = _ => true,
            GetDefaultStartupRoots = () => throw new InvalidOperationException("must not reach default"),
            GetFixedDriveRoots = () => throw new InvalidOperationException("must not inspect disks"),
            FilterCrawlRootsAsync = (roots, _) => Task.FromResult(roots),
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = (roots, _, _, _) =>
            {
                batches.Add(roots.ToArray());
                return Task.FromResult(new MxiFileIndexStore.MxiRefreshSummary(roots.Count, 0, 0));
            },
            StopMxiIndexing = () => { },
            ShowToast = (_, _) => throw new InvalidOperationException("unexpected toast")
        });
        provider.Add(coordinator);
        var picker = new MaintenanceFakeFolderPicker(a + Path.DirectorySeparatorChar,
            Path.Combine(b, "..", "b"), b + Path.DirectorySeparatorChar, c);
        var view = new AwSettingsView(null!, provider, static () => { }, initialSection: "search")
        {
            StorageProviderOverride = () => picker
        };
        await view.WaitSearchIndexOperationsForTestAsync();
        batches.Clear();

        Click(view.BuildSearchLocationPickerButton(scope));
        await view.WaitMaintenanceActionForTestAsync();
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.True(picker.LastOptions?.AllowMultiple);
        Assert.Equal(1, picker.OpenCalls);
        Assert.All(picker.Folders, folder => Assert.True(folder.Disposed));
        Assert.Equal([a, b, c], scope.CustomFolders);
        Assert.Equal(1, scope.Writes);
        Assert.Single(batches);
        Assert.Equal([a, b, c], batches[0]);

        picker = new MaintenanceFakeFolderPicker(b, a);
        view.StorageProviderOverride = () => picker;
        Click(view.BuildSearchLocationPickerButton(scope));
        await view.WaitMaintenanceActionForTestAsync();
        Assert.Single(batches);
        Assert.Equal(1, scope.Writes);

        picker = new MaintenanceFakeFolderPicker();
        view.StorageProviderOverride = () => picker;
        Click(view.BuildSearchLocationPickerButton(scope));
        await view.WaitMaintenanceActionForTestAsync();
        Assert.Equal(1, scope.Writes);

        var section = view.BuildSearchLocationSection(scope);
        Assert.Null(FindByRole(section, "search-location-remove-btn").OnClick);
        var selected = Walk(section).OfType<Div>().Single(row => row.Attributes["data-role"] == "search-location-row" && row.Attributes["data-path"] == b);
        Click(selected);
        Click(FindByRole(view.BuildSearchLocationSection(scope), "search-location-remove-btn"));
        await view.WaitMaintenanceActionForTestAsync();
        Assert.Equal([a, c], scope.CustomFolders);
        Assert.Equal(2, scope.Writes);
        Assert.Equal(2, batches.Count);
        Assert.Equal([a, c], batches[1]);
        Assert.False(await view.RemoveMaintenanceSearchLocationAsync(scope, b));
        Assert.Equal(2, scope.Writes);
    }

    [Fact]
    public async Task DatabaseStorage_UsesInspectionResult_AndSuppressesStaleCompletion()
    {
        var provider = new FakeProvider();
        provider.Add<ISettingsService>(new MemorySettings());
        provider.Add<IGlobalSearchScopeService>(new MemoryScope([]));
        var view = new AwSettingsView(null!, provider, static () => { }, initialSection: "search");
        var current = new DatabaseStorageStatus(64 * 1024 * 1024L, 1024, 20 * 1024 * 1024L, 4096, 16384, 5120, 2);
        var old = new TaskCompletionSource<(DatabaseStorageStatus?, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        view.MaintenanceDatabaseInspectionOverride = (_, _) =>
            ++calls == 1 ? old.Task : Task.FromResult<(DatabaseStorageStatus?, long)>((current, 7));

        var first = view.RefreshMaintenanceDatabaseStatusAsync();
        await view.RefreshMaintenanceDatabaseStatusAsync();
        var text = view.MaintenanceDatabaseStatusForTest;
        Assert.NotNull(text);
        Assert.Contains("64", text);
        Assert.Equal(text, FindByRole(view.BuildDatabaseMaintenanceSection(), "database-storage-row").Attributes["data-status"]);
        old.SetResult((new DatabaseStorageStatus(1, 0, 0, 4096, 1, 0, 0), 0));
        await first;
        Assert.Equal(text, view.MaintenanceDatabaseStatusForTest);

        static string Render(string key, object?[] values) => key + ":" + string.Join("|", values);
        Assert.StartsWith("storage.status.incremental_reclaimable:", AwSettingsView.FormatMaintenanceDatabaseStatus(current, 0, false, Render));
        Assert.StartsWith("storage.status.legacy_search_cache:", AwSettingsView.FormatMaintenanceDatabaseStatus(current, 7, true, Render));
        Assert.Equal("", AwSettingsView.FormatMaintenanceDatabaseStatus(null, 7, true, Render));
    }

    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        if (node is ElementNode el)
            foreach (var child in el.Children)
                foreach (var item in Walk(child))
                    yield return item;
    }

    private static Div FindByRole(Node node, string role)
        => Walk(node).OfType<Div>().Single(e => e.Attributes["data-role"] == role);

    private static void Click(Div button)
    {
        Assert.NotNull(button.OnClick);
        button.OnClick!(null!);
    }

    private sealed class FakeProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];
        public void Add<T>(T value) where T : class => _map[typeof(T)] = value;
        public object? GetService(Type serviceType) => _map.GetValueOrDefault(serviceType);
    }

    private sealed class MemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _map = [];
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _map.GetValueOrDefault(key);
        public T Get<T>(string key, T defaultValue)
        {
            if (!_map.TryGetValue(key, out var raw)) return defaultValue;
            try
            {
                return typeof(T).IsEnum ? (T)Enum.Parse(typeof(T), raw, true)
                    : (T)Convert.ChangeType(raw, typeof(T));
            }
            catch { return defaultValue; }
        }
        public void Set(string key, string value) { _map[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_map);
    }

    private sealed class MemoryScope(IEnumerable<string> folders) : IGlobalSearchScopeService
    {
        private string[] _folders = folders.ToArray();
        public GlobalSearchScope Scope { get; set; } = GlobalSearchScope.CustomFolders;
        public IReadOnlyList<string> CustomFolders => _folders;
        public int Writes { get; private set; }
        public void SetCustomFolders(IEnumerable<string> next) { _folders = next.ToArray(); Writes++; }
    }

    private sealed class FakeFolderSize : IFolderSizeService
    {
        public FolderSizeRuntimeStats Stats { get; set; }
        public List<string> Recalculated { get; } = [];
        public int Cleared { get; private set; }
        public bool IsEnabled => Stats.IsEnabled;
        public event Action<IReadOnlyList<string>>? SizesUpdated;
        public event Action? StateChanged;
        public FolderSizeSnapshot GetCached(string path) => FolderSizeSnapshot.Empty;
        public void HydrateCache(IReadOnlyList<string> folderPaths) => throw new InvalidOperationException("no scan");
        public void RequestVisible(string parentDirectory, IReadOnlyList<string> childFolderPaths) => throw new InvalidOperationException("no scan");
        public Task<DirectorySizeResult> CalculateImmediateAsync(string path, CancellationToken ct = default) => throw new InvalidOperationException("no scan");
        public void NotifyPathsChanged(IReadOnlyList<string> changedPaths) => SizesUpdated?.Invoke(changedPaths);
        public void NotifyForegroundActivity() { }
        public void RecalculateDirectory(string path) { Recalculated.Add(path); StateChanged?.Invoke(); }
        public void ClearCache() { Cleared++; StateChanged?.Invoke(); }
        public void ReloadSettings() => StateChanged?.Invoke();
        public FolderSizeRuntimeStats GetStats() => Stats;
    }
}

// Reused by pre-existing search-settings regression tests. Non-file URI prevents
// DirectoryAccess.Current from being touched; local path is a synthetic picker result.
internal sealed class MaintenanceFakeFolderPicker(params string[] paths) : IStorageProvider
{
    public sealed class FakeFolder(string path) : IStorageFolder
    {
        public string Name => "synthetic";
        public Uri Path { get; } = new("fake://settings-test/folder");
        public string? TryGetLocalPath() => path;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    public FakeFolder[] Folders { get; } = paths.Select(path => new FakeFolder(path)).ToArray();
    public bool CanOpen => false;
    public bool CanSave => false;
    public bool CanPickFolder => true;
    public int OpenCalls { get; private set; }
    public FolderPickerOpenOptions? LastOptions { get; private set; }
    public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options)
    {
        OpenCalls++;
        LastOptions = options;
        return Task.FromResult<IReadOnlyList<IStorageFolder>>(Folders);
    }
    public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options) => throw new InvalidOperationException("not a file picker");
    public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options) => throw new InvalidOperationException("not a save picker");
    public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath) => throw new InvalidOperationException("no lookup");
    public Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath) => throw new InvalidOperationException("no lookup");
}
