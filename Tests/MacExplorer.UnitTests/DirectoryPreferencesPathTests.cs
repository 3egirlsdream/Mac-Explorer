using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "FileList")]
public sealed class DirectoryPreferencesPathTests
{
    [Fact]
    public void NormalizesLocalAndRemotePathsConsistently()
    {
        Assert.Equal("/", DirectoryPreferencesPath.Normalize("/"));
        Assert.Equal("/tmp/docs", DirectoryPreferencesPath.Normalize("/tmp/docs/"));
        Assert.Equal("/tmp/docs", DirectoryPreferencesPath.Normalize("/tmp/docs"));
        Assert.Equal("__remote:srv:/", DirectoryPreferencesPath.Normalize("__remote:srv:/"));
        Assert.Equal("__remote:srv:/work/a", DirectoryPreferencesPath.Normalize("__remote:srv:/work/a/"));
        Assert.Equal("__remote:srv:/work/a", DirectoryPreferencesPath.Normalize("__remote:srv:/work/a"));
    }

    [Fact]
    public void DirectoryPreferencesRoundTripsGridLayoutAndDensityAndReadsLegacyJson()
    {
        var original = new DirectoryPreferences(
            SortField.Name, true, SortPriority.Folders,
            [260, 140, 96, 180],
            false, false, false,
            ViewMode: ViewMode.Grid,
            GridLayoutStyle: GridLayoutStyle.Waterfall,
            GridDensity: GridDensity.Comfortable);

        var json = JsonSerializer.Serialize(original, AppJsonContext.Default.DirectoryPreferences);
        var restored = JsonSerializer.Deserialize(json, AppJsonContext.Default.DirectoryPreferences);
        Assert.NotNull(restored);
        Assert.Equal(GridLayoutStyle.Waterfall, restored!.GridLayoutStyle);
        Assert.Equal(GridDensity.Comfortable, restored.GridDensity);

        var legacy = new DirectoryPreferences(
            SortField.Name, true, SortPriority.Folders,
            [260, 140, 96, 180],
            false, false, false,
            ViewMode: ViewMode.Grid);
        var legacyJson = JsonSerializer.Serialize(legacy, AppJsonContext.Default.DirectoryPreferences);
        Assert.DoesNotContain("GridLayoutStyle", legacyJson);
        Assert.DoesNotContain("GridDensity", legacyJson);
        var restoredLegacy = JsonSerializer.Deserialize(legacyJson, AppJsonContext.Default.DirectoryPreferences);
        Assert.NotNull(restoredLegacy);
        Assert.Null(restoredLegacy!.GridLayoutStyle);
        Assert.Null(restoredLegacy.GridDensity);

        const string legacyWithFiltersJson = """{"Sort":2,"Ascending":false,"Priority":1,"Filters":{"FileName":"invoice","Columns":{"Name":["A\u2013D"]}},"Columns":[300,160,100,230],"PreviewPane":true,"MetadataPanel":false,"InfoPanel":true}""";
        var restoredFromFilters = JsonSerializer.Deserialize(legacyWithFiltersJson, AppJsonContext.Default.DirectoryPreferences);
        Assert.NotNull(restoredFromFilters);
        Assert.Equal(SortField.Size, restoredFromFilters!.Sort);
        Assert.False(restoredFromFilters.Ascending);
        Assert.True(restoredFromFilters.PreviewPane);
        Assert.True(restoredFromFilters.InfoPanel);
        Assert.Equal([300d, 160d, 100d, 230d], restoredFromFilters.Columns);
    }

    [Fact]
    public void DirectoryDefaultsSettingsRoundTripsAndValidatesEnumValues()
    {
        var settings = new InMemorySettings();
        Assert.Equal(DirectoryDefaultsSettings.Default, DirectoryDefaultsSettings.Read(settings));
        Assert.True(DirectoryDefaultsSettings.IsSettingKey(DirectoryDefaultsSettings.OverrideLocalKey));
        Assert.False(DirectoryDefaultsSettings.IsSettingKey("ViewMode"));

        DirectoryDefaultsSettings.SetOverrideLocal(settings, true);
        DirectoryDefaultsSettings.SetViewMode(settings, ViewMode.Gallery);
        DirectoryDefaultsSettings.SetGridLayoutStyle(settings, GridLayoutStyle.Waterfall);
        DirectoryDefaultsSettings.SetGridDensity(settings, GridDensity.Comfortable);
        DirectoryDefaultsSettings.SetSortField(settings, SortField.Modified);
        DirectoryDefaultsSettings.SetSortAscending(settings, false);
        DirectoryDefaultsSettings.SetSortPriority(settings, SortPriority.Folders);
        DirectoryDefaultsSettings.SetGroupField(settings, GroupField.Type);

        var read = DirectoryDefaultsSettings.Read(settings);
        Assert.True(read.OverrideLocal);
        Assert.Equal(ViewMode.Gallery, read.ViewMode);
        Assert.Equal(GridLayoutStyle.Waterfall, read.GridLayoutStyle);
        Assert.Equal(GridDensity.Comfortable, read.GridDensity);
        Assert.Equal(SortField.Modified, read.SortField);
        Assert.False(read.SortAscending);
        Assert.Equal(SortPriority.Folders, read.SortPriority);
        Assert.Equal(GroupField.Type, read.GroupField);

        settings.Set(DirectoryDefaultsSettings.ViewModeKey, "9999");
        Assert.Equal(ViewMode.List, DirectoryDefaultsSettings.Read(settings).ViewMode);
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T).IsEnum && Enum.TryParse(typeof(T), raw, true, out var e)) return (T)e;
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_values);
    }
}
