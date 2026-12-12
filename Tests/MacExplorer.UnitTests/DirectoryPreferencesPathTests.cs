using MacExplorer.Services;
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
}
