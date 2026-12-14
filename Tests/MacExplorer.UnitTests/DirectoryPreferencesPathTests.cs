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
            FileListFilterState.Empty, [260, 140, 96, 180],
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
            FileListFilterState.Empty, [260, 140, 96, 180],
            false, false, false,
            ViewMode: ViewMode.Grid);
        var legacyJson = JsonSerializer.Serialize(legacy, AppJsonContext.Default.DirectoryPreferences);
        Assert.DoesNotContain("GridLayoutStyle", legacyJson);
        Assert.DoesNotContain("GridDensity", legacyJson);
        var restoredLegacy = JsonSerializer.Deserialize(legacyJson, AppJsonContext.Default.DirectoryPreferences);
        Assert.NotNull(restoredLegacy);
        Assert.Null(restoredLegacy!.GridLayoutStyle);
        Assert.Null(restoredLegacy.GridDensity);
    }
}
