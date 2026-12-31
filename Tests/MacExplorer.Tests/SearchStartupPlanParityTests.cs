using MacExplorer.Services;
using MacExplorer.Services.Search;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SearchStartupPlanParityTests
{
    [Fact]
    public void StartupCheck_EmptyCustomOrChangedScopeNeverStartsStalePlan()
    {
        var settings = new MemorySettings();
        var scope = new FakeScope();
        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.Equal(StartupIndexScope.Custom, SearchIndexSettings.GetScope(settings));
        SearchIndexSettings.SetEnabled(settings, true);
        Assert.Empty(SearchIndexSettings.ResolveStartupRoots(settings, scope));
        Assert.False(App.IsSearchStartupPlanCurrent(settings, scope, StartupIndexScope.Custom, []));
        var fixture = System.IO.Directory.CreateTempSubdirectory("fkfinder-index-plan-test-");
        try
        {
            scope.SetCustomFolders([fixture.FullName]);
            var plan = SearchIndexSettings.ResolveStartupRoots(settings, scope);
            Assert.Equal([fixture.FullName], plan);
            Assert.True(App.IsSearchStartupPlanCurrent(settings, scope, StartupIndexScope.Custom, plan));
            scope.SetCustomFolders([]);
            Assert.False(App.IsSearchStartupPlanCurrent(settings, scope, StartupIndexScope.Custom, plan));
            scope.SetCustomFolders([fixture.FullName]);
            SearchIndexSettings.SetEnabled(settings, false);
            Assert.False(App.IsSearchStartupPlanCurrent(settings, scope, StartupIndexScope.Custom, plan));
            SearchIndexSettings.SetEnabled(settings, true);
            SearchIndexSettings.SetScope(settings, StartupIndexScope.Default);
            // Mismatched scope short circuits, so even a synthetic test never resolves actual default user roots.
            Assert.False(App.IsSearchStartupPlanCurrent(settings, scope, StartupIndexScope.Custom, plan));
        }
        finally { fixture.Delete(); }
    }

    [Fact]
    public async Task ActualStartup_EmptyCustomNeverResolvesBackendOrIndexer()
    {
        var settings = new MemorySettings();
        var scope = new FakeScope();
        var spy = new NoIndexServiceProvider(settings, scope);
        var previous = App.Services;
        App.Services = spy;
        try
        {
            await App.StartSearchIndexAsync(CancellationToken.None, TimeSpan.Zero);
            Assert.DoesNotContain(typeof(IGlobalSearchScopeService), spy.Requested);
            SearchIndexSettings.SetEnabled(settings, true);
            await App.StartSearchIndexAsync(CancellationToken.None, TimeSpan.Zero);
            Assert.Contains(typeof(IGlobalSearchScopeService), spy.Requested);
            Assert.All(spy.Requested, t => Assert.True(t == typeof(ISettingsService) || t == typeof(IGlobalSearchScopeService), t.FullName));
        }
        finally { App.Services = previous; }
    }

    private sealed class NoIndexServiceProvider(ISettingsService settings, IGlobalSearchScopeService scope) : IServiceProvider
    {
        public List<Type> Requested { get; } = [];
        public object? GetService(Type type)
        {
            Requested.Add(type);
            if (type == typeof(ISettingsService)) return settings;
            if (type == typeof(IGlobalSearchScopeService)) return scope;
            throw new InvalidOperationException("Unexpected indexing service resolution: " + type.FullName);
        }
    }

    private sealed class FakeScope : IGlobalSearchScopeService
    {
        public GlobalSearchScope Scope { get; set; }
        public IReadOnlyList<string> CustomFolders { get; private set; } = [];
        public void SetCustomFolders(IEnumerable<string> folders) => CustomFolders = folders.ToArray();
    }

    private sealed class MemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _data = [];
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _data.GetValueOrDefault(key);
        public T Get<T>(string key, T defaultValue) => Get(key) is { } raw && typeof(T) == typeof(bool)
            && bool.TryParse(raw, out var parsed) ? (T)(object)parsed : defaultValue;
        public void Set(string key, string value) { _data[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_data);
    }
}
