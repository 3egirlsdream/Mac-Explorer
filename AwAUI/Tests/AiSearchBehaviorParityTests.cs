using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiSearchBehaviorParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly FeatureAccessService? _previousAccess;

    public AiSearchBehaviorParityTests()
    {
        _previousAccess = FeatureAccess.Current;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        FeatureAccess.Current = _previousAccess;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    // ── Helpers & Fakes ──

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static async Task<FeatureAccessService> CreateDeniedFeatureAccessAsync()
    {
        var denied = new FeatureAccessService(subscription: null, store: null, enabled: true);
        await denied.StartAsync();
        return denied;
    }

    private static FeatureAccessService CreateAllowedFeatureAccess()
        => new(subscription: null, store: null, enabled: false);

    private static AiSearchView CreateView(
        IServiceProvider services,
        Action<string> onSearch,
        string initialMode = "text",
        Action<string>? onModeChanged = null)
    {
        return new AiSearchView(onSearch, services, initialMode, onModeChanged)
        {
            PostToUiForTesting = static action => action()
        };
    }

    private static ServiceProvider BuildServices(
        IAiTagService? aiTagService,
        ISearchService? searchService = null,
        IApplicationLauncherService? launcherService = null)
    {
        var sc = new ServiceCollection();
        if (aiTagService != null)
            sc.AddSingleton(aiTagService);
        if (searchService != null)
            sc.AddSingleton(searchService);
        if (launcherService != null)
            sc.AddSingleton(launcherService);
        return sc.BuildServiceProvider();
    }

    private static string? TryGetAttribute(ElementNode el, string name)
    {
        try
        {
            return el.Attributes[name]?.ToString();
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static List<string> CollectTexts(Node? node)
    {
        var texts = new List<string>();
        void Walk(Node? n)
        {
            if (n == null) return;
            if (n is Component c)
            {
                Walk(BuildNode(c));
                return;
            }
            if (n is TextNode tn && !string.IsNullOrEmpty(tn.Text))
                texts.Add(tn.Text);
            if (n is Text t && !string.IsNullOrEmpty(t.Content))
                texts.Add(t.Content);
            if (n is ElementNode el)
            {
                foreach (var child in el.Children)
                    Walk(child);
            }
        }
        Walk(node);
        return texts;
    }

    private static List<ElementNode> CollectElements(Node? node, Func<ElementNode, bool> predicate)
    {
        var result = new List<ElementNode>();
        void Walk(Node? n)
        {
            if (n == null) return;
            if (n is Component c)
            {
                Walk(BuildNode(c));
                return;
            }
            if (n is ElementNode el)
            {
                if (predicate(el))
                    result.Add(el);
                foreach (var child in el.Children)
                    Walk(child);
            }
        }
        Walk(node);
        return result;
    }

    private static Input FindSearchInput(Node root)
        => Assert.Single(CollectElements(root, static el => el is Input).Cast<Input>());

    private static ElementNode FindClickableByText(Node root, string text)
    {
        var matches = CollectElements(root, el =>
            el.OnClick != null
            && CollectTexts(el).Any(t => string.Equals(t, text, StringComparison.Ordinal)));
        return matches.Last();
    }

    private static ElementNode? FindByTitle(Node root, string title)
        => CollectElements(root, el => string.Equals(TryGetAttribute(el, "title"), title, StringComparison.Ordinal))
            .FirstOrDefault();

    private static ElementNode FindFacetChip(Node root, string label)
    {
        var matches = CollectElements(root, el =>
            (el.Class.Text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("tag-chip") ?? false)
            && CollectTexts(el).Any(t => string.Equals(t, label, StringComparison.Ordinal)));
        return Assert.Single(matches);
    }

    private static ElementNode FindResultRow(Node root, string fullPath)
    {
        var matches = CollectElements(root, el =>
            (el.Class.Text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("ai-result-row") ?? false)
            && string.Equals(TryGetAttribute(el, "title"), fullPath, StringComparison.Ordinal));
        return Assert.Single(matches);
    }

    private static void Click(ElementNode el)
    {
        Assert.NotNull(el.OnClick);
        el.OnClick!(new PointerEvent("click", false));
    }

    private static KeyEvent MakeKeyEvent(string key)
    {
        var t = typeof(KeyEvent);
        KeyEvent? ev = null;
        foreach (var ctor in t.GetConstructors().OrderBy(c => c.GetParameters().Length))
        {
            var ps = ctor.GetParameters();
            var args = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (p.ParameterType == typeof(string))
                    args[i] = string.Equals(p.Name, "key", StringComparison.OrdinalIgnoreCase) ? key : "keydown";
                else if (p.HasDefaultValue)
                    args[i] = p.DefaultValue;
                else if (!p.ParameterType.IsValueType || Nullable.GetUnderlyingType(p.ParameterType) != null)
                    args[i] = null;
                else
                    args[i] = Activator.CreateInstance(p.ParameterType);
            }
            ev = (KeyEvent)ctor.Invoke(args);
            break;
        }
        Assert.NotNull(ev);
        var prop = t.GetProperty("Key", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
            prop.SetValue(ev, key);
        else
            t.GetField("<Key>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(ev, key);
        Assert.Equal(key, ev!.Key);
        return ev;
    }

    private static AiCategory CreateAiCategory(string tagType, string tagValue, int fileCount)
    {
        var type = typeof(AiCategory);
        foreach (var ctor in type.GetConstructors().OrderBy(c => c.GetParameters().Length))
        {
            var ps = ctor.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == type)
                continue;
            if (ps.Length == 0)
            {
                var inst = (AiCategory)ctor.Invoke(null);
                TrySetProp(inst, nameof(AiCategory.TagType), tagType);
                TrySetProp(inst, nameof(AiCategory.TagValue), tagValue);
                TrySetProp(inst, nameof(AiCategory.FileCount), fileCount);
                return inst;
            }
            var args = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (string.Equals(p.Name, nameof(AiCategory.TagType), StringComparison.OrdinalIgnoreCase))
                    args[i] = tagType;
                else if (string.Equals(p.Name, nameof(AiCategory.TagValue), StringComparison.OrdinalIgnoreCase))
                    args[i] = tagValue;
                else if (string.Equals(p.Name, nameof(AiCategory.FileCount), StringComparison.OrdinalIgnoreCase))
                    args[i] = fileCount;
                else if (p.HasDefaultValue)
                    args[i] = p.DefaultValue;
                else if (!p.ParameterType.IsValueType || Nullable.GetUnderlyingType(p.ParameterType) != null)
                    args[i] = null;
                else
                    args[i] = Activator.CreateInstance(p.ParameterType);
            }
            var created = (AiCategory)ctor.Invoke(args);
            TrySetProp(created, nameof(AiCategory.TagType), tagType);
            TrySetProp(created, nameof(AiCategory.TagValue), tagValue);
            TrySetProp(created, nameof(AiCategory.FileCount), fileCount);
            return created;
        }
        throw new InvalidOperationException("Unable to construct AiCategory.");
    }

    private static FaceCluster CreateFaceCluster(int id, string displayName, int faceCount)
    {
        var type = typeof(FaceCluster);
        foreach (var ctor in type.GetConstructors().OrderBy(c => c.GetParameters().Length))
        {
            var ps = ctor.GetParameters();
            if (ps.Length == 1 && ps[0].ParameterType == type)
                continue;
            if (ps.Length == 0)
            {
                var inst = (FaceCluster)ctor.Invoke(null);
                TrySetProp(inst, nameof(FaceCluster.Id), id);
                TrySetProp(inst, nameof(FaceCluster.DisplayName), displayName);
                TrySetProp(inst, nameof(FaceCluster.FaceCount), faceCount);
                return inst;
            }
            var args = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (string.Equals(p.Name, nameof(FaceCluster.Id), StringComparison.OrdinalIgnoreCase))
                    args[i] = id;
                else if (string.Equals(p.Name, nameof(FaceCluster.DisplayName), StringComparison.OrdinalIgnoreCase))
                    args[i] = displayName;
                else if (string.Equals(p.Name, nameof(FaceCluster.FaceCount), StringComparison.OrdinalIgnoreCase))
                    args[i] = faceCount;
                else if (p.HasDefaultValue)
                    args[i] = p.DefaultValue;
                else if (!p.ParameterType.IsValueType || Nullable.GetUnderlyingType(p.ParameterType) != null)
                    args[i] = null;
                else
                    args[i] = Activator.CreateInstance(p.ParameterType);
            }
            var created = (FaceCluster)ctor.Invoke(args);
            TrySetProp(created, nameof(FaceCluster.Id), id);
            TrySetProp(created, nameof(FaceCluster.DisplayName), displayName);
            TrySetProp(created, nameof(FaceCluster.FaceCount), faceCount);
            return created;
        }
        throw new InvalidOperationException("Unable to construct FaceCluster.");
    }

    private static void TrySetProp(object target, string propertyName, object? value)
    {
        var prop = target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
            prop.SetValue(target, value);
    }

    private sealed record SearchByTagCall(string TagValue, string? TagType, int Limit);

    private sealed class FakeAiTagService : IAiTagService
    {
        private int _totalCalls;
        private int _popularTextCalls;
        private int _faceClusterCalls;
        private int _categoryCalls;

        public int TotalCallCount => Volatile.Read(ref _totalCalls);
        public int PopularTextCalls => Volatile.Read(ref _popularTextCalls);
        public int FaceClusterCalls => Volatile.Read(ref _faceClusterCalls);
        public int CategoryCalls => Volatile.Read(ref _categoryCalls);

        public ConcurrentQueue<SearchByTagCall> SearchByTagCalls { get; } = new();
        public ConcurrentQueue<(string TagType, string TagValue)> CategoryFilePathCalls { get; } = new();
        public ConcurrentQueue<int> ClusterFilePathCalls { get; } = new();

        public Func<int, int, Task<IReadOnlyList<AiCategory>>>? OnGetPopularTextTags { get; set; }
        public Func<string, string?, int, Task<IReadOnlyList<string>>>? OnSearchByTag { get; set; }
        public Func<Task<IReadOnlyList<FaceCluster>>>? OnGetAllFaceClusters { get; set; }
        public Func<int, Task<IReadOnlyList<string>>>? OnGetFilePathsForCluster { get; set; }
        public Func<Task<IReadOnlyList<string>>>? OnGetAllTagTypes { get; set; }
        public Func<string, Task<IReadOnlyList<AiCategory>>>? OnGetCategoriesByType { get; set; }
        public Func<string, string, Task<IReadOnlyList<string>>>? OnGetFilePathsForCategory { get; set; }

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
        {
            Interlocked.Increment(ref _totalCalls);
            SearchByTagCalls.Enqueue(new SearchByTagCall(tagValue, tagType, limit));
            return OnSearchByTag != null
                ? OnSearchByTag(tagValue, tagType, limit)
                : Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<IReadOnlyList<AiCategory>> SearchCategoriesAsync(string query, int limit = 5)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);

        public Task<IReadOnlyList<AiCategory>> GetPopularTextTagsAsync(int limit = 40, int minLength = 2)
        {
            Interlocked.Increment(ref _totalCalls);
            Interlocked.Increment(ref _popularTextCalls);
            return OnGetPopularTextTags != null
                ? OnGetPopularTextTags(limit, minLength)
                : Task.FromResult<IReadOnlyList<AiCategory>>([]);
        }

        public Task<IReadOnlyList<FaceCluster>> GetAllFaceClustersAsync()
        {
            Interlocked.Increment(ref _totalCalls);
            Interlocked.Increment(ref _faceClusterCalls);
            return OnGetAllFaceClusters != null
                ? OnGetAllFaceClusters()
                : Task.FromResult<IReadOnlyList<FaceCluster>>([]);
        }

        public Task<IReadOnlyList<string>> GetFilePathsForClusterAsync(int clusterId)
        {
            Interlocked.Increment(ref _totalCalls);
            ClusterFilePathCalls.Enqueue(clusterId);
            return OnGetFilePathsForCluster != null
                ? OnGetFilePathsForCluster(clusterId)
                : Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task SetClusterNameAsync(int clusterId, string name) => Task.CompletedTask;
        public Task MergeClustersAsync(int targetClusterId, int sourceClusterId) => Task.CompletedTask;
        public Task RunClusteringAsync(float distanceThreshold = 0.5f) => Task.CompletedTask;

        public Task<IReadOnlyList<AiCategory>> GetCategoriesByTypeAsync(string tagType)
        {
            Interlocked.Increment(ref _totalCalls);
            Interlocked.Increment(ref _categoryCalls);
            return OnGetCategoriesByType != null
                ? OnGetCategoriesByType(tagType)
                : Task.FromResult<IReadOnlyList<AiCategory>>([]);
        }

        public Task<IReadOnlyList<string>> GetAllTagTypesAsync()
        {
            Interlocked.Increment(ref _totalCalls);
            return OnGetAllTagTypes != null
                ? OnGetAllTagTypes()
                : Task.FromResult<IReadOnlyList<string>>([]);
        }

        public Task<IReadOnlyList<string>> GetFilePathsForCategoryAsync(string tagType, string tagValue)
        {
            Interlocked.Increment(ref _totalCalls);
            CategoryFilePathCalls.Enqueue((tagType, tagValue));
            return OnGetFilePathsForCategory != null
                ? OnGetFilePathsForCategory(tagType, tagValue)
                : Task.FromResult<IReadOnlyList<string>>([]);
        }

        public void Dispose() { }
    }

    private sealed class FakeSearchService : ISearchService
    {
        private int _callCount;
        public int CallCount => Volatile.Read(ref _callCount);
        public ConcurrentQueue<(string Directory, string Pattern, int MaxResults)> Calls { get; } = new();

        public async IAsyncEnumerable<FileSystemEntry> SearchAsync(
            string directory,
            string pattern,
            int maxResults = 500,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _callCount);
            Calls.Enqueue((directory, pattern, maxResults));
            await Task.Yield();
            yield return new FileSystemEntry
            {
                Name = $"{pattern}.txt",
                FullPath = $"/Users/fake/{pattern}.txt",
                IsDirectory = false,
                LastModified = DateTime.UtcNow
            };
        }
    }

    private sealed class FakeApplicationLauncherService : IApplicationLauncherService
    {
        public List<string> OpenedFilePaths { get; } = [];
        public List<string> RevealedPaths { get; } = [];
        public Func<string, Task>? OnOpenFile { get; set; }
        public Func<string, Task>? OnRevealInFinder { get; set; }

        public Task OpenFileAsync(string filePath)
        {
            OpenedFilePaths.Add(filePath);
            return OnOpenFile != null ? OnOpenFile(filePath) : Task.CompletedTask;
        }

        public Task OpenFileWithAppAsync(string filePath, string bundleIdentifier) => Task.CompletedTask;
        public Task OpenInTerminalAsync(string directoryPath) => Task.CompletedTask;
        public Task OpenInEditorAsync(string path, string cliName, string bundleId) => Task.CompletedTask;

        public Task RevealInFinderAsync(string path)
        {
            RevealedPaths.Add(path);
            return OnRevealInFinder != null ? OnRevealInFinder(path) : Task.CompletedTask;
        }
    }

    // ── Test 1: FeatureAccess gating on mode switch, submit, and facet click ──

    [Fact]
    public async Task FeatureAccessDenied_BlocksAllModesSubmitAndFacet_WithoutStateMutationOrServiceCalls()
    {
        using var allowed = CreateAllowedFeatureAccess();
        using var denied = await CreateDeniedFeatureAccessAsync();

        var upgradeRequests = new List<PremiumFeature>();
        void OnUpgrade(PremiumFeature f) => upgradeRequests.Add(f);
        FeatureAccess.UpgradeRequested += OnUpgrade;

        try
        {
            var ai = new FakeAiTagService
            {
                OnGetPopularTextTags = (_, _) => Task.FromResult<IReadOnlyList<AiCategory>>(
                    [CreateAiCategory("text", "季度总结", 3)]),
                OnGetAllFaceClusters = () => Task.FromResult<IReadOnlyList<FaceCluster>>(
                    [CreateFaceCluster(7, "Alice", 5)]),
                OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>(["/vault/doc.pdf"]),
                OnGetFilePathsForCluster = _ => Task.FromResult<IReadOnlyList<string>>(["/photos/alice.jpg"])
            };
            var searchSvc = new FakeSearchService();
            await using var sp = BuildServices(ai, searchSvc);

            // 1. Passive initial mount & prop restore in denied text & faces modes:
            // must use CanUse (no upgrade prompt, no service call), leaving explicit actions to call TryUse.
            FeatureAccess.Current = denied;
            var onSearchCalls = new List<string>();
            var modeNotifications = new List<string>();

            var textView = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text", onModeChanged: m => modeNotifications.Add(m));
            textView.TriggerInitialLoadForTesting();
            Assert.Null(textView.InFlightFacetTask);
            Assert.Empty(upgradeRequests);
            Assert.Equal(0, ai.TotalCallCount);

            var facesView = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "faces", onModeChanged: m => modeNotifications.Add(m));
            facesView.TriggerInitialLoadForTesting();
            Assert.Null(facesView.InFlightFacetTask);
            Assert.Empty(upgradeRequests);
            Assert.Equal(0, ai.TotalCallCount);

            // Passive prop restore (e.g. switching to a restored denied tab) also must not trigger an upgrade modal
            var restoredView = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text", onModeChanged: m => modeNotifications.Add(m));
            restoredView.TriggerInitialLoadForTesting();
            restoredView.AdoptPropsForTesting(CreateView(sp, q => onSearchCalls.Add(q), initialMode: "faces", onModeChanged: m => modeNotifications.Add(m)));
            Assert.Equal("faces", restoredView.ActiveMode);
            Assert.Null(restoredView.InFlightFacetTask);
            Assert.Empty(upgradeRequests);
            Assert.Empty(modeNotifications);
            Assert.Equal(0, ai.TotalCallCount);

            // 2. Explicit denied mode switching from text -> faces/category/location/time still triggers one upgrade each
            foreach (var label in new[] { "人物", "分类", "地点", "时间" })
            {
                upgradeRequests.Clear();
                var tree = BuildNode(textView);
                Click(FindClickableByText(tree, label));
                Assert.Equal(new[] { PremiumFeature.AiClassification }, upgradeRequests);
                Assert.Equal("text", textView.ActiveMode);
                Assert.Empty(modeNotifications);
                Assert.Equal(0, ai.TotalCallCount);
            }

            // Denied mode switching from faces -> text
            upgradeRequests.Clear();
            Click(FindClickableByText(BuildNode(facesView), "文字搜索"));
            Assert.Equal(new[] { PremiumFeature.ContentSearch }, upgradeRequests);
            Assert.Equal("faces", facesView.ActiveMode);
            Assert.Empty(modeNotifications);
            Assert.Equal(0, ai.TotalCallCount);

            // 3. Denied submit in text mode (Enter + Search button)
            upgradeRequests.Clear();
            var textTree = BuildNode(textView);
            var textInput = FindSearchInput(textTree);
            textInput.OnInput!(new InputEvent("input", "机密合同"));
            textInput.OnSubmit!(default!);
            Click(FindClickableByText(BuildNode(textView), "搜索"));
            Assert.Equal(new[] { PremiumFeature.ContentSearch, PremiumFeature.ContentSearch }, upgradeRequests);
            Assert.Equal("机密合同", textView.CurrentQuery);
            Assert.False(textView.IsSearching);
            Assert.False(textView.HasSearched);
            Assert.Empty(textView.CurrentResults);
            Assert.Equal(0, ai.TotalCallCount);
            Assert.Equal(0, searchSvc.CallCount);
            Assert.Empty(onSearchCalls);

            // Denied submit in faces mode
            upgradeRequests.Clear();
            var facesInput = FindSearchInput(BuildNode(facesView));
            facesInput.OnInput!(new InputEvent("input", "Alice"));
            facesInput.OnSubmit!(default!);
            Assert.Equal(new[] { PremiumFeature.AiClassification }, upgradeRequests);
            Assert.False(facesView.IsSearching);
            Assert.False(facesView.HasSearched);
            Assert.Empty(facesView.CurrentResults);
            Assert.Equal(0, ai.TotalCallCount);
            Assert.Equal(0, searchSvc.CallCount);

            // 4. Denied facet click: load facets while allowed, then revoke access and click chips
            FeatureAccess.Current = allowed;
            var facetTextView = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text");
            facetTextView.TriggerInitialLoadForTesting();
            await facetTextView.InFlightFacetTask!;
            Assert.Equal(1, facetTextView.FacetCount);

            var facetFacesView = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "faces");
            facetFacesView.TriggerInitialLoadForTesting();
            await facetFacesView.InFlightFacetTask!;
            Assert.Equal(1, facetFacesView.FacetCount);

            var callsAfterLoad = ai.TotalCallCount;
            FeatureAccess.Current = denied;

            upgradeRequests.Clear();
            Click(FindFacetChip(BuildNode(facetTextView), "季度总结"));
            Assert.Equal(new[] { PremiumFeature.ContentSearch }, upgradeRequests);
            Assert.Equal("", facetTextView.CurrentQuery);
            Assert.False(facetTextView.HasSearched);
            Assert.False(facetTextView.IsSearching);
            Assert.Empty(facetTextView.CurrentResults);
            Assert.Equal(callsAfterLoad, ai.TotalCallCount);

            upgradeRequests.Clear();
            Click(FindFacetChip(BuildNode(facetFacesView), "Alice"));
            Assert.Equal(new[] { PremiumFeature.AiClassification }, upgradeRequests);
            Assert.False(facetFacesView.HasSearched);
            Assert.False(facetFacesView.IsSearching);
            Assert.Empty(facetFacesView.CurrentResults);
            Assert.Equal(callsAfterLoad, ai.TotalCallCount);
            Assert.Equal(0, searchSvc.CallCount);
            Assert.Empty(onSearchCalls);
        }
        finally
        {
            FeatureAccess.UpgradeRequested -= OnUpgrade;
        }
    }

    // ── Test 2: Text search uses old SearchByTagAsync(query) semantics (tagType=null, limit=200) ──

    [Fact]
    public async Task TextSearch_UsesOldSemantics_NullTagTypeAndLimit200_ForSubmitAndHotWordClick()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var ai = new FakeAiTagService
        {
            OnGetPopularTextTags = (_, _) => Task.FromResult<IReadOnlyList<AiCategory>>(
                [CreateAiCategory("text", "财务报表", 4)]),
            OnSearchByTag = (q, tagType, limit) => Task.FromResult<IReadOnlyList<string>>(
                [$"/docs/ocr_{q}.png", $"/docs/summary_{q}.pdf"])
        };
        var searchSvc = new FakeSearchService();
        await using var sp = BuildServices(ai, searchSvc);

        var onSearchCalls = new List<string>();
        var view = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text");
        view.TriggerInitialLoadForTesting();
        await view.InFlightFacetTask!;

        // Submit query in text mode
        var input = FindSearchInput(BuildNode(view));
        input.OnInput!(new InputEvent("input", "年度计划"));
        input.OnSubmit!(default!);
        Assert.NotNull(view.InFlightSearchTask);
        await view.InFlightSearchTask!;

        var submitCall = Assert.Single(ai.SearchByTagCalls);
        Assert.Equal("年度计划", submitCall.TagValue);
        Assert.Null(submitCall.TagType);
        Assert.Equal(200, submitCall.Limit);
        Assert.Equal(new[] { "/docs/ocr_年度计划.png", "/docs/summary_年度计划.pdf" }, view.CurrentResults);
        Assert.Equal(0, searchSvc.CallCount);
        Assert.Empty(onSearchCalls);

        // Click hot word chip in text mode
        Click(FindFacetChip(BuildNode(view), "财务报表"));
        Assert.NotNull(view.InFlightSearchTask);
        await view.InFlightSearchTask!;

        var calls = ai.SearchByTagCalls.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal("财务报表", calls[1].TagValue);
        Assert.Null(calls[1].TagType);
        Assert.Equal(200, calls[1].Limit);
        Assert.Equal("财务报表", view.CurrentQuery);
        Assert.Equal(new[] { "/docs/ocr_财务报表.png", "/docs/summary_财务报表.pdf" }, view.CurrentResults);
        Assert.Equal(0, searchSvc.CallCount);
        Assert.Empty(onSearchCalls);
    }

    // ── Test 3: Zero results stay on AI page, preserve query, no auto filename fallback, explicit button uses original query ──

    [Fact]
    public async Task ZeroResults_PreservesQueryAndStaysOnAiPage_NoAutoFallback_ExplicitButtonPassesOriginalQuery()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var ai = new FakeAiTagService
        {
            OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([])
        };
        var searchSvc = new FakeSearchService();
        await using var sp = BuildServices(ai, searchSvc);

        var onSearchCalls = new List<string>();
        var view = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text");
        view.TriggerInitialLoadForTesting();
        await view.InFlightFacetTask!;

        var input = FindSearchInput(BuildNode(view));
        input.OnInput!(new InputEvent("input", "不存在的关键字"));
        input.OnSubmit!(default!);
        await view.InFlightSearchTask!;

        // Zero results must stay on AI page, keep original query, never auto-fallback to ISearchService or onSearch
        Assert.Equal("text", view.ActiveMode);
        Assert.Equal("不存在的关键字", view.CurrentQuery);
        Assert.True(view.HasSearched);
        Assert.False(view.IsSearching);
        Assert.Empty(view.CurrentResults);
        Assert.Equal(0, searchSvc.CallCount);
        Assert.Empty(onSearchCalls);

        var zeroTree = BuildNode(view);
        var zeroTexts = CollectTexts(zeroTree);
        Assert.Contains("未找到匹配结果", zeroTexts);
        Assert.Contains("按文件名搜索", zeroTexts);

        // Only explicit user click on the ordinary filename search button triggers onSearch with unchanged original query
        Click(FindClickableByText(zeroTree, "按文件名搜索"));
        Assert.Equal(new[] { "不存在的关键字" }, onSearchCalls);
        Assert.Equal("不存在的关键字", view.CurrentQuery);
        Assert.Equal(0, searchSvc.CallCount);
    }

    // ── Test 4: Facet zero results across modes never fall back to ISearchService or navigate away ──

    [Fact]
    public async Task FacetZeroResults_NeverFallsBackToHomeSearchOrNavigatesAway()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var ai = new FakeAiTagService
        {
            OnGetPopularTextTags = (_, _) => Task.FromResult<IReadOnlyList<AiCategory>>(
                [CreateAiCategory("text", "空白热词", 1)]),
            OnGetAllFaceClusters = () => Task.FromResult<IReadOnlyList<FaceCluster>>(
                [CreateFaceCluster(9, "Bob", 2)]),
            OnGetAllTagTypes = () => Task.FromResult<IReadOnlyList<string>>(["scene"]),
            OnGetCategoriesByType = t => Task.FromResult<IReadOnlyList<AiCategory>>(t switch
            {
                "scene" => [CreateAiCategory("scene", "海边", 2)],
                "location" => [CreateAiCategory("location", "上海", 3)],
                "date" => [CreateAiCategory("date", "2026-01", 4)],
                _ => []
            }),
            OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([]),
            OnGetFilePathsForCluster = _ => Task.FromResult<IReadOnlyList<string>>([]),
            OnGetFilePathsForCategory = (_, _) => Task.FromResult<IReadOnlyList<string>>([])
        };
        var searchSvc = new FakeSearchService();
        await using var sp = BuildServices(ai, searchSvc);

        var onSearchCalls = new List<string>();
        var cases = new (string Mode, string ChipLabel)[]
        {
            ("text", "空白热词"),
            ("faces", "Bob"),
            ("category", "海边"),
            ("location", "上海"),
            ("time", "2026-01")
        };

        foreach (var (mode, chipLabel) in cases)
        {
            var view = CreateView(sp, q => onSearchCalls.Add(q), initialMode: mode);
            view.TriggerInitialLoadForTesting();
            await view.InFlightFacetTask!;

            Click(FindFacetChip(BuildNode(view), chipLabel));
            Assert.NotNull(view.InFlightSearchTask);
            await view.InFlightSearchTask!;

            Assert.Equal(mode, view.ActiveMode);
            Assert.True(view.HasSearched);
            Assert.Empty(view.CurrentResults);
            Assert.Equal(0, searchSvc.CallCount);
            Assert.Empty(onSearchCalls);
        }
    }

    // ── Test 5: Clear button, Escape key, and out-of-order request sequence prevent late stale writes ──

    [Fact]
    public async Task ClearAndEscape_CancelInFlightSearch_BlockLateStaleResults_AndRefreshHotWords()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var popularCall = 0;
        var gates = new Dictionary<string, TaskCompletionSource<IReadOnlyList<string>>>(StringComparer.Ordinal);
        var entered = new Dictionary<string, TaskCompletionSource<bool>>(StringComparer.Ordinal);

        void RegisterGate(string query)
        {
            gates[query] = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            entered[query] = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        RegisterGate("慢请求Esc");
        RegisterGate("慢请求Clear");
        RegisterGate("慢请求A");
        RegisterGate("快请求B");

        var ai = new FakeAiTagService
        {
            OnGetPopularTextTags = (_, _) =>
            {
                var n = Interlocked.Increment(ref popularCall);
                var label = n == 1 ? "初始热词" : $"刷新热词{n}";
                return Task.FromResult<IReadOnlyList<AiCategory>>([CreateAiCategory("text", label, n)]);
            },
            OnSearchByTag = async (q, _, _) =>
            {
                if (entered.TryGetValue(q, out var started))
                    started.TrySetResult(true);
                if (gates.TryGetValue(q, out var tcs))
                    return await tcs.Task.ConfigureAwait(false);
                return [];
            }
        };
        var searchSvc = new FakeSearchService();
        await using var sp = BuildServices(ai, searchSvc);

        var view = CreateView(sp, _ => { }, initialMode: "text");
        view.TriggerInitialLoadForTesting();
        await view.InFlightFacetTask!;
        Assert.Contains("初始热词", CollectTexts(BuildNode(view)));

        // Part A: Escape cancels in-flight search, refreshes hot words, and rejects late response
        var inputA = FindSearchInput(BuildNode(view));
        inputA.OnInput!(new InputEvent("input", "慢请求Esc"));
        inputA.OnSubmit!(default!);
        var slowEscTask = view.InFlightSearchTask!;
        await entered["慢请求Esc"].Task.WaitAsync(TimeSpan.FromSeconds(5));

        var escInput = FindSearchInput(BuildNode(view));
        Assert.NotNull(escInput.OnKeyDown);
        escInput.OnKeyDown!(MakeKeyEvent("Escape"));

        Assert.Equal("", view.CurrentQuery);
        Assert.False(view.HasSearched);
        Assert.False(view.IsSearching);
        Assert.Empty(view.CurrentResults);

        Assert.NotNull(view.InFlightFacetTask);
        await view.InFlightFacetTask!;
        Assert.True(ai.PopularTextCalls >= 2);
        Assert.Contains("刷新热词2", CollectTexts(BuildNode(view)));

        gates["慢请求Esc"].SetResult(["/stale/late_esc.png"]);
        await slowEscTask;
        Assert.Equal("", view.CurrentQuery);
        Assert.False(view.HasSearched);
        Assert.Empty(view.CurrentResults);

        // Part B: Clear button cancels in-flight search, refreshes hot words, and rejects late response
        var inputB = FindSearchInput(BuildNode(view));
        inputB.OnInput!(new InputEvent("input", "慢请求Clear"));
        inputB.OnSubmit!(default!);
        var slowClearTask = view.InFlightSearchTask!;
        await entered["慢请求Clear"].Task.WaitAsync(TimeSpan.FromSeconds(5));

        var clearBtn = FindByTitle(BuildNode(view), "清空");
        Assert.NotNull(clearBtn);
        Click(clearBtn!);

        Assert.Equal("", view.CurrentQuery);
        Assert.False(view.HasSearched);
        Assert.False(view.IsSearching);
        Assert.Empty(view.CurrentResults);
        await view.InFlightFacetTask!;
        Assert.Contains("刷新热词3", CollectTexts(BuildNode(view)));

        gates["慢请求Clear"].SetResult(["/stale/late_clear.png"]);
        await slowClearTask;
        Assert.Equal("", view.CurrentQuery);
        Assert.False(view.HasSearched);
        Assert.Empty(view.CurrentResults);

        // Part C: Out-of-order consecutive searches (slow A, then fast B completes first, then slow A finishes late)
        var inputC1 = FindSearchInput(BuildNode(view));
        inputC1.OnInput!(new InputEvent("input", "慢请求A"));
        inputC1.OnSubmit!(default!);
        var taskA = view.InFlightSearchTask!;
        await entered["慢请求A"].Task.WaitAsync(TimeSpan.FromSeconds(5));

        var inputC2 = FindSearchInput(BuildNode(view));
        inputC2.OnInput!(new InputEvent("input", "快请求B"));
        inputC2.OnSubmit!(default!);
        var taskB = view.InFlightSearchTask!;
        await entered["快请求B"].Task.WaitAsync(TimeSpan.FromSeconds(5));

        gates["快请求B"].SetResult(["/fresh/b.png"]);
        await taskB;
        Assert.Equal(new[] { "/fresh/b.png" }, view.CurrentResults);

        gates["慢请求A"].SetResult(["/stale/a.png"]);
        await taskA;
        Assert.Equal(new[] { "/fresh/b.png" }, view.CurrentResults);
        Assert.Equal(0, searchSvc.CallCount);
    }

    // ── Test 6: Empty, missing, or failing AI service never fabricates fake hot words or time buckets ──

    [Fact]
    public async Task EmptyMissingOrFailingService_NeverFabricatesFakeHotWordsOrFakeTimeBuckets()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        string[] forbiddenFakeLabels =
        [
            "发票", "合同", "截图", "架构图", "证件", "设计稿",
            "最近 7 天", "最近 30 天", "今年"
        ];

        async Task AssertNoFakeChipsAsync(IServiceProvider sp, string mode)
        {
            var view = CreateView(sp, _ => { }, initialMode: mode);
            view.TriggerInitialLoadForTesting();
            if (view.InFlightFacetTask is { } task)
                await task;

            Assert.Equal(0, view.FacetCount);
            var tree = BuildNode(view);
            var texts = CollectTexts(tree);
            foreach (var fake in forbiddenFakeLabels)
                Assert.DoesNotContain(fake, texts);

            var chips = CollectElements(tree, el =>
                el.Class.Text?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("tag-chip") ?? false);
            Assert.Empty(chips);
        }

        // 1. Empty IAiTagService results
        await using (var spEmpty = BuildServices(new FakeAiTagService()))
        {
            await AssertNoFakeChipsAsync(spEmpty, "text");
            await AssertNoFakeChipsAsync(spEmpty, "time");
        }

        // 2. Missing IAiTagService (null)
        await using (var spNull = BuildServices(null))
        {
            await AssertNoFakeChipsAsync(spNull, "text");
            await AssertNoFakeChipsAsync(spNull, "time");
        }

        // 3. Failing IAiTagService (throws)
        var failingAi = new FakeAiTagService
        {
            OnGetPopularTextTags = (_, _) => throw new InvalidOperationException("db error"),
            OnGetCategoriesByType = _ => throw new InvalidOperationException("db error")
        };
        await using (var spFail = BuildServices(failingAi))
        {
            await AssertNoFakeChipsAsync(spFail, "text");
            await AssertNoFakeChipsAsync(spFail, "time");
        }
    }

    // ── Test 7: OpenMatch opens exact existing file and directory via shared launcher without triggering search ──

    [Fact]
    public async Task OpenMatch_ExistingFileAndDirectory_UsesExactPathWithLauncher_WithoutFuzzySearch()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"fkfinder_ai_open_exact_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var existingFile = Path.Combine(tempRoot, "invoice_2026.pdf");
            await File.WriteAllTextAsync(existingFile, "isolated fixture");
            var existingDir = Path.Combine(tempRoot, "receipts_folder");
            Directory.CreateDirectory(existingDir);

            var ai = new FakeAiTagService
            {
                OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([existingFile, existingDir])
            };
            var searchSvc = new FakeSearchService();
            var launcher = new FakeApplicationLauncherService();
            await using var sp = BuildServices(ai, searchSvc, launcher);

            var onSearchCalls = new List<string>();
            var view = CreateView(sp, q => onSearchCalls.Add(q), initialMode: "text");
            view.TriggerInitialLoadForTesting();
            await view.InFlightFacetTask!;

            var input = FindSearchInput(BuildNode(view));
            input.OnInput!(new InputEvent("input", "invoice"));
            input.OnSubmit!(default!);
            await view.InFlightSearchTask!;

            var resultsTree = BuildNode(view);
            Click(FindResultRow(resultsTree, existingFile));
            Click(FindResultRow(resultsTree, existingDir));

            Assert.Equal(new[] { existingFile, existingDir }, launcher.OpenedFilePaths);
            Assert.Empty(onSearchCalls);
            Assert.Equal(0, searchSvc.CallCount);
            Assert.Equal("text", view.ActiveMode);
            Assert.Equal(new[] { existingFile, existingDir }, view.CurrentResults);
            Assert.Null(view.OpenStatusMessage);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ── Test 8: OpenMatch missing path or unavailable launcher shows clear status, keeps AI results, never auto-searches ──

    [Fact]
    public async Task OpenMatch_MissingPathOrUnavailableLauncher_ShowsStatusAndKeepsResults_WithoutAutoSearch()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var tempRoot = Path.Combine(Path.GetTempPath(), $"fkfinder_ai_open_missing_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var existingFile = Path.Combine(tempRoot, "present_doc.txt");
            await File.WriteAllTextAsync(existingFile, "isolated fixture");
            var existingDir = Path.Combine(tempRoot, "present_dir");
            Directory.CreateDirectory(existingDir);
            var missingPath = Path.Combine(tempRoot, "deleted_duplicate.pdf");

            // Case A: Missing path with launcher available
            var aiA = new FakeAiTagService
            {
                OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([missingPath, existingFile])
            };
            var searchSvcA = new FakeSearchService();
            var launcherA = new FakeApplicationLauncherService();
            await using (var spA = BuildServices(aiA, searchSvcA, launcherA))
            {
                var onSearchCalls = new List<string>();
                var view = CreateView(spA, q => onSearchCalls.Add(q), initialMode: "text");
                view.TriggerInitialLoadForTesting();
                await view.InFlightFacetTask!;

                var input = FindSearchInput(BuildNode(view));
                input.OnInput!(new InputEvent("input", "duplicate"));
                input.OnSubmit!(default!);
                await view.InFlightSearchTask!;

                var row = FindResultRow(BuildNode(view), missingPath);
                Click(row);

                Assert.Empty(launcherA.OpenedFilePaths);
                Assert.Empty(onSearchCalls);
                Assert.Equal(0, searchSvcA.CallCount);
                Assert.Equal("text", view.ActiveMode);
                Assert.Equal(new[] { missingPath, existingFile }, view.CurrentResults);
                Assert.NotNull(view.OpenStatusMessage);
                Assert.Contains("deleted_duplicate.pdf", view.OpenStatusMessage);
                Assert.Contains(view.OpenStatusMessage, CollectTexts(BuildNode(view)));

                // Reveal button on missing path also guards existence without calling launcher
                var revealBtn = FindByTitle(row, "在访达中显示");
                Assert.NotNull(revealBtn);
                Click(revealBtn!);
                Assert.Empty(launcherA.RevealedPaths);
                Assert.Empty(onSearchCalls);

                // Opening the valid match clears the prior error status and opens exact path
                Click(FindResultRow(BuildNode(view), existingFile));
                Assert.Equal(new[] { existingFile }, launcherA.OpenedFilePaths);
                Assert.Null(view.OpenStatusMessage);
                Assert.Empty(onSearchCalls);
            }

            // Case B: Launcher unavailable (null) for existing file and directory
            var aiB = new FakeAiTagService
            {
                OnSearchByTag = (_, _, _) => Task.FromResult<IReadOnlyList<string>>([existingFile, existingDir])
            };
            var searchSvcB = new FakeSearchService();
            await using (var spB = BuildServices(aiB, searchSvcB, launcherService: null))
            {
                var onSearchCalls = new List<string>();
                var view = CreateView(spB, q => onSearchCalls.Add(q), initialMode: "text");
                view.TriggerInitialLoadForTesting();
                await view.InFlightFacetTask!;

                var input = FindSearchInput(BuildNode(view));
                input.OnInput!(new InputEvent("input", "present"));
                input.OnSubmit!(default!);
                await view.InFlightSearchTask!;

                Click(FindResultRow(BuildNode(view), existingFile));
                Assert.Empty(onSearchCalls);
                Assert.Equal(0, searchSvcB.CallCount);
                Assert.Equal("text", view.ActiveMode);
                Assert.Equal(new[] { existingFile, existingDir }, view.CurrentResults);
                Assert.NotNull(view.OpenStatusMessage);
                Assert.Contains("不可用", view.OpenStatusMessage);
                Assert.Contains(view.OpenStatusMessage, CollectTexts(BuildNode(view)));

                Click(FindResultRow(BuildNode(view), existingDir));
                Assert.Empty(onSearchCalls);
                Assert.Equal(0, searchSvcB.CallCount);
                Assert.Equal(new[] { existingFile, existingDir }, view.CurrentResults);
                Assert.NotNull(view.OpenStatusMessage);
                Assert.Contains("不可用", view.OpenStatusMessage);
            }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }
}
