using MacExplorer.Indexing;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class StartupIndexSettingsTests
{
    [Fact]
    public void StartupIndexingDefaultsToOffWithCustomScope()
    {
        var settings = new FakeSettingsService();
        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.Equal(StartupIndexScope.Custom, SearchIndexSettings.GetScope(settings));

        var scopeService = new GlobalSearchScopeService(settings);
        Assert.Empty(SearchIndexSettings.ResolveStartupRoots(settings, scopeService));
    }

    [Fact]
    public void ResolvesCustomAndDefaultScopesAccurately()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "MExplorer_IdxScope_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var missingDir = Path.Combine(tempRoot, "missing");
            var settings = new FakeSettingsService();
            var scopeService = new GlobalSearchScopeService(settings);
            scopeService.SetCustomFolders([tempRoot, missingDir]);

            SearchIndexSettings.SetEnabled(settings, true);
            Assert.True(SearchIndexSettings.IsEnabled(settings));
            Assert.Equal([tempRoot], SearchIndexSettings.ResolveStartupRoots(settings, scopeService));

            SearchIndexSettings.SetScope(settings, StartupIndexScope.Default);
            Assert.Equal(StartupIndexScope.Default, SearchIndexSettings.GetScope(settings));
            Assert.Equal(RuntimePaths.StartupIndexRoots, SearchIndexSettings.ResolveStartupRoots(settings, scopeService));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task StopAllRootsClearsActiveRootsAndAllowsRestart()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "MExplorer_IdxStop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "index.db");
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            var config = new IndexConfiguration { DatabasePath = dbPath };
            var catalog = new SearchCatalog(factory);
            await using (var indexer = new SearchIndexer(
                catalog,
                config,
                new NoopPinyin(),
                new NoopChangeSource()))
            {
                Assert.True(indexer.EnsureRoot(tempRoot));
                Assert.Equal(1, indexer.GetRuntimeSummary().TotalRoots);

                indexer.StopAllRoots();
                Assert.Equal((0, 0), indexer.GetRuntimeSummary());

                // Must stay usable for subsequent manual searches or re-enabling startup indexing.
                Assert.True(indexer.EnsureRoot(tempRoot));
                Assert.Equal(1, indexer.GetRuntimeSummary().TotalRoots);
                await WaitForPhaseAsync(indexer, tempRoot, SearchIndexPhase.Ready);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch (IOException) { }
        }
    }

    [Fact]
    public async Task ReenablingExistingIndexRunsIncrementalUpdateAndFormatsCurrentFileName()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "MExplorer_IdxInc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var alpha = Path.Combine(tempRoot, "alpha.txt");
            var beta = Path.Combine(tempRoot, "beta.txt");
            await File.WriteAllTextAsync(alpha, "1");
            await File.WriteAllTextAsync(beta, "2");

            var dbPath = Path.Combine(tempRoot, ".test-index", "index.db");
            Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
            var factory = new DatabaseConnectionFactory(dbPath);
            SqliteSchema.EnsureInitialized(factory);
            var config = new IndexConfiguration { DatabasePath = dbPath };
            var catalog = new SearchCatalog(factory);
            await using (var indexer = new SearchIndexer(
                catalog,
                config,
                new NoopPinyin(),
                new NoopChangeSource()))
            {
                Assert.True(indexer.EnsureRoot(tempRoot));
                await WaitForPhaseAsync(indexer, tempRoot, SearchIndexPhase.Ready);

                indexer.StopAllRoots();
                await Task.Delay(50);

                var gamma = Path.Combine(tempRoot, "gamma.txt");
                await File.WriteAllTextAsync(gamma, "3");

                indexer.EnsureIncrementalUpdate(tempRoot);
                await WaitForPhaseAsync(indexer, tempRoot, SearchIndexPhase.Ready);

                var status = indexer.Observe(tempRoot).Status;
                Assert.True(status.IsIncremental);
                // Existing files stay untouched; only the new file is written on incremental update.
                Assert.Equal(1, status.ChangedEntries);

                var liveStatus = new SearchIndexStatus(
                    tempRoot,
                    SearchIndexPhase.Building,
                    IndexedEntries: 42,
                    CurrentPath: gamma,
                    IsIncremental: true,
                    ChangedEntries: 1);
                Assert.Contains("gamma.txt", liveStatus.Description, StringComparison.Ordinal);
                Assert.Contains("增量更新", liveStatus.Description, StringComparison.Ordinal);
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static async Task WaitForPhaseAsync(SearchIndexer indexer, string root, SearchIndexPhase targetPhase)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var (status, changed) = indexer.Observe(root);
            if (status.Phase == targetPhase)
                return;
            var remaining = deadline - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
                break;
            await Task.WhenAny(changed, Task.Delay(remaining));
        }
        Assert.Equal(targetPhase, indexer.Observe(root).Status.Phase);
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var val)) return defaultValue;
            if (typeof(T) == typeof(bool) && bool.TryParse(val, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(string)) return (T)(object)val;
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? string.Empty);
        public void SetDeferred(string key, string value) => Set(key, value);
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class NoopPinyin : IPinyinInitials
    {
        public string GetInitials(string name) => string.Empty;
    }

    private sealed class NoopChangeSource : ISearchChangeSource
    {
        public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
            => new NoopDisposable();
    }

    private sealed class NoopDisposable : IDisposable
    {
        public void Dispose() { }
    }
}
