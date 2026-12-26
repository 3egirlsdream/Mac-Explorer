using System.Runtime.CompilerServices;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Search")]
public sealed class GlobalSearchTests : FileListViewModelTestBase
{
    [Fact]
    public async Task SearchOmniboxProviderQueriesTheAppWideIndex()
    {
        var entry = new FileSystemEntry
        {
            FullPath = "/Users/example/Archives/2026-invoice.pdf",
            Name = "2026-invoice.pdf",
            Extension = ".pdf"
        };
        var search = new RecordingSearchService([entry]);
        var scope = new GlobalSearchScopeService(new InMemorySettingsService())
        {
            Scope = GlobalSearchScope.CustomFolders
        };
        scope.SetCustomFolders(["/Users/example"]);
        var provider = new SearchOmniboxProvider(scope, search);

        var results = await provider.GetSuggestionsAsync(null!, "invoice", CancellationToken.None);

        Assert.Equal("invoice", search.LastPattern);
        var result = Assert.Single(results);
        Assert.Equal(entry.FullPath, result.Value);
        Assert.Same(entry, result.Entry);
        Assert.Equal("/Users/example/Archives/2026-invoice.pdf", result.Subtitle);
    }

    [Fact]
    public void CustomFolderAppendPreservesExistingLocations()
    {
        var settings = new InMemorySettingsService();
        var service = new GlobalSearchScopeService(settings);
        service.SetCustomFolders(["/tmp/mac-explorer-first"]);

        service.SetCustomFolders(service.CustomFolders.Concat(["/tmp/mac-explorer-second"]));

        Assert.Contains("/tmp/mac-explorer-first", service.CustomFolders);
        Assert.Contains("/tmp/mac-explorer-second", service.CustomFolders);
        Assert.Equal(2, service.CustomFolders.Count);
    }

    [Theory]
    [InlineData("/Users/example/Downloads/crashlog.ips", true)]
    [InlineData("~/Downloads/report.pdf", true)]
    [InlineData("file:///Users/example/report.pdf", true)]
    [InlineData("path:Downloads/2026 report", false)]
    [InlineData("invoice", false)]
    public async Task SearchOmniboxProviderSkipsExplicitPathInputs(string input, bool shouldSkip)
    {
        var entry = new FileSystemEntry
        {
            FullPath = "/Users/example/Downloads/report.pdf",
            Name = "report.pdf",
            Extension = ".pdf"
        };
        var search = new RecordingSearchService([entry]);
        var scope = new GlobalSearchScopeService(new InMemorySettingsService())
        {
            Scope = GlobalSearchScope.CustomFolders
        };
        scope.SetCustomFolders(["/Users/example"]);
        var provider = new SearchOmniboxProvider(scope, search);

        var results = await provider.GetSuggestionsAsync(null!, input, TestContext.Current.CancellationToken);

        Assert.Equal(shouldSkip, search.LastPattern == null);
        if (shouldSkip)
            Assert.Empty(results);
        else
            Assert.Single(results);
    }

    [Fact]
    public async Task OmniboxProgressiveYieldsFastPathBeforeSlowSearchCompletes()
    {
        var root = Directory.CreateTempSubdirectory("MacExplorer_Progressive_");
        try
        {
            var file = Path.Combine(root.FullName, "crashlog-test.ips");
            await File.WriteAllTextAsync(file, "log", TestContext.Current.CancellationToken);
            var releaseSlow = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowProvider = new BlockingOmniboxProvider(10, releaseSlow.Task,
                new OmniboxSuggestion(OmniboxSuggestionKind.Result, "Slow", "/slow", "/slow", "", ""));

            OmniboxService.ClearProviders();
            try
            {
                OmniboxService.RegisterProvider(new PathOmniboxProvider());
                OmniboxService.RegisterProvider(slowProvider);
                using var vm = CreateViewModel(new FakeFileService(root.FullName));
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await using var enumerator = OmniboxService
                    .GetSuggestionsProgressiveAsync(vm, file, cts.Token, TimeSpan.FromMilliseconds(50))
                    .GetAsyncEnumerator(cts.Token);

                Assert.True(await enumerator.MoveNextAsync());
                var firstBatch = enumerator.Current;
                Assert.Single(firstBatch);
                Assert.Equal(file, firstBatch[0].Value);
                Assert.False(releaseSlow.Task.IsCompleted);

                releaseSlow.TrySetResult(true);
                Assert.True(await enumerator.MoveNextAsync());
                Assert.Equal(2, enumerator.Current.Count);
                Assert.Equal(file, enumerator.Current[0].Value);
                Assert.Equal("/slow", enumerator.Current[1].Value);
            }
            finally
            {
                OmniboxService.ClearProviders();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PathOmniboxProviderCompletesMatchingFilesAndDirectories()
    {
        var root = Directory.CreateTempSubdirectory("MacExplorer_PathComplete_");
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(root.FullName, "crash-dir")).FullName;
            var file = Path.Combine(root.FullName, "crashlog-123.ips");
            await File.WriteAllTextAsync(file, "log", TestContext.Current.CancellationToken);
            using var vm = CreateViewModel(new FakeFileService(root.FullName));

            var results = await new PathOmniboxProvider().GetSuggestionsAsync(
                vm, Path.Combine(root.FullName, "crash"), TestContext.Current.CancellationToken);

            Assert.Equal(2, results.Count);
            Assert.Equal(dir, results[0].Value);
            Assert.Equal(file, results[1].Value);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class BlockingOmniboxProvider(int priority, Task gate, OmniboxSuggestion result) : IOmniboxProvider
    {
        public string Name => "Blocking";
        public int Priority => priority;

        public async Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
            FileListViewModel viewModel, string input, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return [result];
        }
    }

    [Fact]
    public async Task ExactMatchInSecondRootOutranksFortyEarlierPrefixes()
    {
        var scope = new GlobalSearchScopeService(new InMemorySettingsService()) { Scope = GlobalSearchScope.CustomFolders };
        scope.SetCustomFolders(["/first", "/second"]);
        var earlier = Enumerable.Range(0, 40).Select(i => new FileSystemEntry
            { FullPath = $"/first/report{i:D2}", Name = $"report{i:D2}" }).ToArray();
        var exact = new FileSystemEntry { FullPath = "/second/report", Name = "report" };
        var search = new RecordingSearchService(earlier, [exact]);
        var results = await new SearchOmniboxProvider(scope, search).GetSuggestionsAsync(null!, "report", default);
        Assert.Equal(40, results.Count);
        Assert.Same(exact, results[0].Entry);
    }

    private sealed class RecordingSearchService(IReadOnlyList<FileSystemEntry> results, IReadOnlyList<FileSystemEntry>? second = null) : ISearchService
    {
        public string? LastPattern { get; private set; }

        public async IAsyncEnumerable<FileSystemEntry> SearchAsync(string directory, string pattern, int maxResults = 500,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastPattern = pattern;
            foreach (var entry in (directory == "/second" ? second ?? results : results).Take(maxResults))
            {
                await Task.Yield();
                yield return entry;
            }
        }
    }

}
