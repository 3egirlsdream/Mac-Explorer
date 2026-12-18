using MacExplorer.Indexing;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "PerformancePipeline")]
public sealed class PerformancePipelineTests
{
    [Fact]
    public void FileSystemEntry_IconDisplayNamePreservesTheNameAndExtensionEnds()
    {
        var entry = new FileSystemEntry
        {
            Name = "a-very-long-file-name.csproj"
        };

        Assert.Equal(entry.Name, entry.IconDisplayName);
        Assert.Equal("a-very-long-file-name.csproj", entry.DisplayName);
        Assert.Equal("a-very-long-file-name.csproj", entry.Name);

        entry = new FileSystemEntry { Name = "a-much-longer-file-name-with-a-distinct-ending.csproj" };
        Assert.StartsWith("a-much-longer", entry.IconDisplayName);
        Assert.EndsWith("csproj", entry.IconDisplayName);
        Assert.Contains("…", entry.IconDisplayName);
    }

}
