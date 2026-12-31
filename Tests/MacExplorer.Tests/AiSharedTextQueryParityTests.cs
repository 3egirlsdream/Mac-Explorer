using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiSharedTextQueryParityTests
{
    [Fact]
    public async Task SearchAiTagsAsync_OlderSlowerQueryDoesNotOverwriteNewerQuery()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        var fileA = harness.AddFile("alpha.png");
        var fileB = harness.AddFile("beta.png");

        var gateA = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateB = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AiTags.SearchHandler = (query, _, _) => query switch
        {
            "A" => gateA.Task,
            "B" => gateB.Task,
            _ => Task.FromResult<IReadOnlyList<string>>([])
        };

        var queryChangedEvents = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileListViewModel.CurrentTextSearchQuery))
                queryChangedEvents.Add(harness.ViewModel.CurrentTextSearchQuery);
        };

        var taskA = harness.ViewModel.SearchAiTagsAsync("A");
        var taskB = harness.ViewModel.SearchAiTagsAsync("B");

        gateB.SetResult([fileB.FullPath]);
        await taskB;

        Assert.Equal("B", harness.ViewModel.CurrentTextSearchQuery);
        Assert.Equal("搜索: B", harness.ViewModel.CurrentAiContextLabel);
        Assert.Single(harness.ViewModel.Entries);
        Assert.Equal(fileB.FullPath, harness.ViewModel.Entries[0].FullPath);
        Assert.Contains("\"B\"", harness.ViewModel.StatusText);
        Assert.False(harness.ViewModel.IsLoading);
        Assert.Contains("B", queryChangedEvents);
        Assert.False(harness.Files.LastResolveAppIconsToken.IsCancellationRequested);

        // Select B's entry and attach metadata, then ensure stale A cannot disturb any state.
        harness.ViewModel.SelectEntry(harness.ViewModel.Entries[0]);
        var metadataB = new FileMetadata { FullPath = fileB.FullPath, Name = fileB.Name };
        harness.ViewModel.CurrentMetadata = metadataB;

        var stalePropertyChanges = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, e) => stalePropertyChanges.Add(e.PropertyName);

        gateA.SetResult([fileA.FullPath]);
        await taskA;

        Assert.Equal("B", harness.ViewModel.CurrentTextSearchQuery);
        Assert.Equal("搜索: B", harness.ViewModel.CurrentAiContextLabel);
        Assert.Single(harness.ViewModel.Entries);
        Assert.Equal(fileB.FullPath, harness.ViewModel.Entries[0].FullPath);
        Assert.Single(harness.ViewModel.SelectedEntries);
        Assert.Equal(fileB.FullPath, harness.ViewModel.SelectedEntries[0].FullPath);
        Assert.Same(metadataB, harness.ViewModel.CurrentMetadata);
        Assert.Contains("\"B\"", harness.ViewModel.StatusText);
        Assert.False(harness.ViewModel.IsLoading);
        Assert.DoesNotContain(nameof(FileListViewModel.CurrentTextSearchQuery), stalePropertyChanges);
        Assert.DoesNotContain(nameof(FileListViewModel.CurrentAiContextLabel), stalePropertyChanges);
        Assert.DoesNotContain(nameof(FileListViewModel.Entries), stalePropertyChanges);
        Assert.DoesNotContain(nameof(FileListViewModel.StatusText), stalePropertyChanges);
        Assert.DoesNotContain(nameof(FileListViewModel.IsLoading), stalePropertyChanges);
    }

    [Fact]
    public async Task ClearTextSearchQuery_SynchronouslyInvalidatesAndClearsAiTextPage_ThenRefreshReloadsTokens()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        harness.AiTags.PopularTextTags =
        [
            new AiCategory { TagType = "text", TagValue = "invoice", FileCount = 3 },
            new AiCategory { TagType = "text", TagValue = "receipt", FileCount = 2 }
        ];
        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        var fileA = harness.AddFile("a.png");
        var fileB = harness.AddFile("b.png");
        var gateB = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AiTags.SearchHandler = (query, _, _) => query switch
        {
            "A" => Task.FromResult<IReadOnlyList<string>>([fileA.FullPath]),
            "B" => gateB.Task,
            _ => Task.FromResult<IReadOnlyList<string>>([])
        };

        await harness.ViewModel.SearchAiTagsAsync("A");
        harness.ViewModel.SelectEntry(harness.ViewModel.Entries[0]);
        harness.ViewModel.CurrentMetadata = new FileMetadata { FullPath = fileA.FullPath, Name = fileA.Name };

        var queryChangedEvents = new List<string?>();
        harness.ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FileListViewModel.CurrentTextSearchQuery))
                queryChangedEvents.Add(harness.ViewModel.CurrentTextSearchQuery);
        };

        var slowTaskB = harness.ViewModel.SearchAiTagsAsync("B");
        harness.ViewModel.ClearTextSearchQuery();

        // Synchronous invalidation and cleanup on current AI text page.
        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Null(harness.ViewModel.CurrentAiContextLabel);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.Empty(harness.ViewModel.SelectedEntries);
        Assert.Null(harness.ViewModel.CurrentMetadata);
        Assert.Equal(string.Empty, harness.ViewModel.StatusText);
        Assert.False(harness.ViewModel.IsLoading);
        Assert.Contains((string?)null, queryChangedEvents);

        // Stale in-flight B finishing after Clear cannot commit.
        gateB.SetResult([fileB.FullPath]);
        await slowTaskB;

        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Null(harness.ViewModel.CurrentAiContextLabel);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.False(harness.ViewModel.IsLoading);

        // Caller refreshes to reload hot text tokens.
        harness.AiTags.PopularTextTags =
        [
            new AiCategory { TagType = "text", TagValue = "contract", FileCount = 5 }
        ];
        await harness.ViewModel.RefreshAsync();

        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.Single(harness.ViewModel.TextTokens);
        Assert.Equal("contract", harness.ViewModel.TextTokens[0].TagValue);
        Assert.False(harness.ViewModel.IsLoading);
    }

    [Fact]
    public async Task ClearTextSearchQuery_OffAiTextPage_DoesNotClearDirectoryEntriesOrSelection()
    {
        using var harness = new SharedAiHarness();
        var doc = harness.AddFile("report.txt");
        await harness.ViewModel.NavigateToAsync(harness.TempRoot);
        harness.ViewModel.SelectEntry(harness.ViewModel.Entries[0]);

        harness.ViewModel.ClearTextSearchQuery();

        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Single(harness.ViewModel.Entries);
        Assert.Equal(doc.FullPath, harness.ViewModel.Entries[0].FullPath);
        Assert.Single(harness.ViewModel.SelectedEntries);
        Assert.Equal(doc.FullPath, harness.ViewModel.SelectedEntries[0].FullPath);
    }

    [Fact]
    public async Task NavigationDuringInFlightQuery_PreventsStaleOverwrite()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        var dirFile = harness.AddFile("local.txt");
        var aiFile = harness.AddFile("ocr.png");

        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        var gateA = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AiTags.SearchHandler = (_, _, _) => gateA.Task;

        var taskA = harness.ViewModel.SearchAiTagsAsync("A");
        await harness.ViewModel.NavigateToAsync(harness.TempRoot);

        gateA.SetResult([aiFile.FullPath]);
        await taskA;

        Assert.False(harness.ViewModel.IsAiView);
        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Null(harness.ViewModel.CurrentAiContextLabel);
        Assert.Equal(harness.TempRoot, harness.ViewModel.CurrentPath);
        Assert.Contains(harness.ViewModel.Entries, e => e.FullPath == dirFile.FullPath);
        Assert.DoesNotContain("AI 搜索", harness.ViewModel.StatusText);
        Assert.False(harness.ViewModel.IsLoading);
    }

    [Fact]
    public async Task DisposeDuringInFlightQuery_PreventsStaleOverwrite()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        var aiFile = harness.AddFile("ocr.png");
        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        var gateA = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AiTags.SearchHandler = (_, _, _) => gateA.Task;

        var taskA = harness.ViewModel.SearchAiTagsAsync("A");
        harness.ViewModel.Dispose();

        gateA.SetResult([aiFile.FullPath]);
        await taskA;

        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Null(harness.ViewModel.CurrentAiContextLabel);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.DoesNotContain("\"A\"", harness.ViewModel.StatusText);
    }

    [Fact]
    public async Task RefreshAsync_UsesAiCurrentTextSearchQuery_NotOrdinarySearchQuery()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        var file1 = harness.AddFile("match1.png");
        var file2 = harness.AddFile("match2.png");
        var wrongFile = harness.AddFile("wrong.png");

        harness.AiTags.PopularTextTags =
        [
            new AiCategory { TagType = "text", TagValue = "popular", FileCount = 4 }
        ];
        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        // Set ordinary file-search query to a different value to prove AI refresh ignores _search.SearchQuery.
        harness.Search.SearchQuery = "ordinary-query";

        var recordedQueries = new List<string>();
        var currentOcrResults = new List<string> { file1.FullPath };
        harness.AiTags.SearchHandler = (query, _, _) =>
        {
            recordedQueries.Add(query);
            return Task.FromResult<IReadOnlyList<string>>(
                query == "ocr-term" ? currentOcrResults.ToArray() : [wrongFile.FullPath]);
        };

        await harness.ViewModel.SearchAiTagsAsync("ocr-term");
        Assert.Single(harness.ViewModel.Entries);
        Assert.Equal("ocr-term", harness.ViewModel.CurrentTextSearchQuery);

        currentOcrResults.Add(file2.FullPath);
        await harness.ViewModel.RefreshAsync();

        Assert.Equal(new[] { "ocr-term", "ocr-term" }, recordedQueries);
        Assert.Equal("ocr-term", harness.ViewModel.CurrentTextSearchQuery);
        Assert.Equal(2, harness.ViewModel.Entries.Count);
        Assert.False(harness.ViewModel.IsLoading);
        Assert.False(harness.Files.LastResolveAppIconsToken.IsCancellationRequested);

        // After ClearTextSearchQuery, RefreshAsync reloads tokens even while ordinary SearchQuery is non-null.
        harness.ViewModel.ClearTextSearchQuery();
        await harness.ViewModel.RefreshAsync();

        Assert.Equal(new[] { "ocr-term", "ocr-term" }, recordedQueries);
        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.Single(harness.ViewModel.TextTokens);
        Assert.Equal("popular", harness.ViewModel.TextTokens[0].TagValue);
    }

    [Fact]
    public async Task SearchAiTagsAsync_WhenFeatureDenied_PreservesStateAndSkipsQuery()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        using var harness = new SharedAiHarness();
        await harness.ViewModel.NavigateToAiViewAsync(AiViewMode.TextSearch);

        var searchCalls = 0;
        harness.AiTags.SearchHandler = (_, _, _) =>
        {
            Interlocked.Increment(ref searchCalls);
            return Task.FromResult<IReadOnlyList<string>>([]);
        };

        var previous = FeatureAccess.Current;
        using var denied = new FeatureAccessService(subscription: null, store: null, enabled: true);
        FeatureAccess.Current = denied;
        try
        {
            await harness.ViewModel.SearchAiTagsAsync("blocked");
        }
        finally
        {
            FeatureAccess.Current = previous;
        }

        Assert.Equal(0, searchCalls);
        Assert.Null(harness.ViewModel.CurrentTextSearchQuery);
        Assert.Null(harness.ViewModel.CurrentAiContextLabel);
        Assert.Empty(harness.ViewModel.Entries);
        Assert.False(harness.ViewModel.IsLoading);
    }

    private sealed class SharedAiHarness : IDisposable
    {
        public string TempRoot { get; }
        public FakeFileService Files { get; }
        public FakeAiTagService AiTags { get; }
        public SearchViewModel Search { get; }
        public FileListViewModel ViewModel { get; }

        public SharedAiHarness()
        {
            TempRoot = Path.Combine(Path.GetTempPath(), $"fkfinder-ai-parity-{Guid.NewGuid():N}");
            Directory.CreateDirectory(TempRoot);

            Files = new FakeFileService(TempRoot);
            AiTags = new FakeAiTagService();
            var navigation = new NavigationViewModel(Files);
            var fileOps = new FileOpsViewModel(fileService: Files, aiTagService: AiTags);
            Search = new SearchViewModel();
            var archive = new ArchiveViewModel(fileService: Files);
            var ai = new AiViewModel(aiTagService: AiTags, fileService: Files, isAnalysisSupported: true);
            var pinned = new PinnedFoldersViewModel();
            var sortFilter = new SortFilterViewModel();

            ViewModel = new FileListViewModel(
                navigation,
                fileOps,
                Search,
                archive,
                ai,
                pinned,
                sortFilter,
                Files);
        }

        public FileSystemEntry AddFile(string name)
        {
            var fullPath = Path.Combine(TempRoot, name);
            var entry = new FileSystemEntry
            {
                FullPath = fullPath,
                Name = name,
                IsDirectory = false,
                Extension = Path.GetExtension(name),
                Size = 128,
                LastModified = DateTime.UtcNow,
                Created = DateTime.UtcNow
            };
            Files.AddEntry(entry);
            return entry;
        }

        public void Dispose()
        {
            ViewModel.Dispose();
            AiTags.Dispose();
            try
            {
                if (Directory.Exists(TempRoot))
                    Directory.Delete(TempRoot, recursive: true);
            }
            catch
            {
            }
        }
    }

    private sealed class FakeFileService : IFileService
    {
        private readonly ConcurrentDictionary<string, FileSystemEntry> _entries = new(StringComparer.Ordinal);
        public CancellationToken LastResolveAppIconsToken { get; private set; }

        public FakeFileService(string root)
        {
            HomeDirectory = root;
            RootDirectory = Path.GetPathRoot(root) ?? "/";
            TrashDirectory = Path.Combine(root, ".Trash");
        }

        public string HomeDirectory { get; }
        public string RootDirectory { get; }
        public string TrashDirectory { get; }

        public void AddEntry(FileSystemEntry entry) => _entries[entry.FullPath] = entry;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<FileSystemEntry> items = _entries.Values
                .Where(e => string.Equals(Path.GetDirectoryName(e.FullPath), path, StringComparison.Ordinal))
                .ToArray();
            return Task.FromResult(items);
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken);
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult(_entries.TryGetValue(path, out var entry) ? entry : null);

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_entries.ContainsKey(path) || Directory.Exists(path));

        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;

        public Task ResolveAppIconsAsync(
            IEnumerable<FileSystemEntry> entries,
            Action? onBatchResolved = null,
            CancellationToken cancellationToken = default)
        {
            LastResolveAppIconsToken = cancellationToken;
            return Task.CompletedTask;
        }

        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeAiTagService : IAiTagService
    {
        public Func<string, string?, int, Task<IReadOnlyList<string>>>? SearchHandler { get; set; }
        public IReadOnlyList<AiCategory> PopularTextTags { get; set; } = [];

        public Task<bool> IsFileAnalyzedAsync(string filePath, long fileModifiedTicks, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task<IReadOnlyList<(string Path, long ModifiedTicks)>> GetUnanalyzedFilesAsync(
            IReadOnlyList<string> filePaths, IReadOnlyList<long> modifiedTicks, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string Path, long ModifiedTicks)>>([]);
        public Task<IReadOnlyList<string>> GetAnalyzedPathsInDirectoryAsync(string parentPath, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task SaveAnalysisResultAsync(string filePath, long fileModifiedTicks, ImageAnalysisResult result, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task DeleteAnalysisForFileAsync(string filePath) => Task.CompletedTask;
        public Task DeleteAnalysisForFilesAsync(IReadOnlyList<string> filePaths) => Task.CompletedTask;
        public Task DeleteAnalysisForPathPrefixAsync(string pathPrefix) => Task.CompletedTask;
        public Task UpdateFilePathAsync(string oldPath, string newPath) => Task.CompletedTask;
        public Task<IReadOnlyList<AiTag>> GetTagsForFileAsync(string filePath, bool includeText = true)
            => Task.FromResult<IReadOnlyList<AiTag>>([]);
        public Task<IReadOnlyList<string>> SearchByTagAsync(string tagValue, string? tagType = null, int limit = 200)
            => SearchHandler?.Invoke(tagValue, tagType, limit) ?? Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<AiCategory>> SearchCategoriesAsync(string query, int limit = 5)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);
        public Task<IReadOnlyList<AiCategory>> GetPopularTextTagsAsync(int limit = 40, int minLength = 2)
            => Task.FromResult(PopularTextTags);
        public Task<IReadOnlyList<FaceCluster>> GetAllFaceClustersAsync()
            => Task.FromResult<IReadOnlyList<FaceCluster>>([]);
        public Task<IReadOnlyList<string>> GetFilePathsForClusterAsync(int clusterId)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task SetClusterNameAsync(int clusterId, string name) => Task.CompletedTask;
        public Task MergeClustersAsync(int targetClusterId, int sourceClusterId) => Task.CompletedTask;
        public Task RunClusteringAsync(float distanceThreshold = 0.5f) => Task.CompletedTask;
        public Task<IReadOnlyList<AiCategory>> GetCategoriesByTypeAsync(string tagType)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);
        public Task<IReadOnlyList<string>> GetAllTagTypesAsync()
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> GetFilePathsForCategoryAsync(string tagType, string tagValue)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public void Dispose() { }
    }
}
