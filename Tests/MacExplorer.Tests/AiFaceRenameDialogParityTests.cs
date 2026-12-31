using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiFaceRenameDialogParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly FeatureAccessService? _previousAccess;

    public AiFaceRenameDialogParityTests()
    {
        _previousAccess = FeatureAccess.Current;
        AwAiFaceRenameDialog.PromptOverrideForTests = null;
        AwAiFaceRenameDialog.UiDispatchOverrideForTests = static work => work();
        AwModalHost.CloseAll();
        ClearToasts();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwAiFaceRenameDialog.PromptOverrideForTests = null;
        AwAiFaceRenameDialog.UiDispatchOverrideForTests = null;
        AwModalHost.CloseAll();
        ClearToasts();
        FeatureAccess.Current = _previousAccess;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    // ── Helpers & Fakes (aligned with AiSearchBehaviorParityTests) ──

    private static void ClearToasts()
    {
        foreach (var item in ToastManager.Snapshot())
            ToastManager.Dismiss(item.Id);
    }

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

    private static Input FindSingleInput(Node root)
        => Assert.Single(CollectElements(root, static el => el is Input).Cast<Input>());

    private static ElementNode FindClickableByText(Node root, string text)
    {
        var matches = CollectElements(root, el =>
            el.OnClick != null
            && CollectTexts(el).Any(t => string.Equals(t, text, StringComparison.Ordinal)));
        return matches.Last();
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

    private static FileSystemEntry CreateFaceEntry(int clusterId, string name, int count = 5) => new()
    {
        FullPath = $"{VirtualPath.AiFacePrefix}{clusterId}",
        Name = name,
        IsDirectory = true,
        IconKey = "ai-face",
        Size = count,
        IsVirtual = true,
        VirtualFolderType = "face",
        VirtualFolderKey = clusterId.ToString(),
        VirtualItemCount = count
    };

    private sealed class Harness : IDisposable
    {
        public FakeAiTagService AiService { get; }
        public FakeFileService FileService { get; }
        public NavigationViewModel Navigation { get; }
        public AiViewModel AiVm { get; }
        public FileListViewModel FileList { get; }

        public Harness(bool browseOnly = false, string initialPath = VirtualPath.AiPeople)
        {
            AiService = new FakeAiTagService();
            FileService = new FakeFileService();
            Navigation = new NavigationViewModel(FileService)
            {
                CurrentPath = initialPath,
                IsHomePage = false,
                IsAiView = string.Equals(initialPath, VirtualPath.AiPeople, StringComparison.Ordinal)
            };
            var fileOps = new FileOpsViewModel(fileService: FileService, aiTagService: AiService);
            var search = new SearchViewModel();
            var archive = new ArchiveViewModel();
            AiVm = new AiViewModel(aiTagService: AiService, fileService: FileService, isAnalysisSupported: true);
            var pinned = new PinnedFoldersViewModel();
            var sortFilter = new SortFilterViewModel();
            FileList = new FileListViewModel(
                Navigation,
                fileOps,
                search,
                archive,
                AiVm,
                pinned,
                sortFilter,
                FileService)
            {
                IsBrowseOnly = browseOnly
            };
        }

        public FileSystemEntry SeedFace(int clusterId, string displayName, int count = 5)
        {
            AiVm.FaceClusters.Add(CreateFaceCluster(clusterId, displayName, count));
            var entry = CreateFaceEntry(clusterId, displayName, count);
            FileList.Entries.Add(entry);
            return entry;
        }

        public void Dispose()
        {
            FileList.Dispose();
            AiService.Dispose();
        }
    }

    private sealed class FakeAiTagService : IAiTagService
    {
        public ConcurrentQueue<(int ClusterId, string Name)> RenameCalls { get; } = new();
        public Func<int, string, Task>? OnSetClusterName { get; set; }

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
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<AiCategory>> SearchCategoriesAsync(string query, int limit = 5)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);

        public Task<IReadOnlyList<AiCategory>> GetPopularTextTagsAsync(int limit = 40, int minLength = 2)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);

        public Task<IReadOnlyList<FaceCluster>> GetAllFaceClustersAsync()
            => Task.FromResult<IReadOnlyList<FaceCluster>>([]);

        public Task<IReadOnlyList<string>> GetFilePathsForClusterAsync(int clusterId)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task SetClusterNameAsync(int clusterId, string name)
        {
            RenameCalls.Enqueue((clusterId, name));
            return OnSetClusterName != null ? OnSetClusterName(clusterId, name) : Task.CompletedTask;
        }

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

    private sealed class FakeFileService : IFileService
    {
        private int _nativeFileOpCalls;
        public int NativeFileOpCalls => Volatile.Read(ref _nativeFileOpCalls);

        private Exception RejectNativeOp(string operation)
        {
            Interlocked.Increment(ref _nativeFileOpCalls);
            return new InvalidOperationException($"Native file operation '{operation}' must never be called for virtual face rename.");
        }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw RejectNativeOp(nameof(CreateFolderAsync));
        public Task<string> CreateFileAsync(string parentPath, string name) => throw RejectNativeOp(nameof(CreateFileAsync));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw RejectNativeOp(nameof(CreateFileWithContentAsync));
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw RejectNativeOp(nameof(DeleteAsync));
        public Task<string?> TrashWithResultAsync(string path) => throw RejectNativeOp(nameof(TrashWithResultAsync));
        public Task RenameAsync(string path, string newName) => throw RejectNativeOp(nameof(RenameAsync));
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw RejectNativeOp(nameof(MoveAsync));
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw RejectNativeOp(nameof(CopyAsync));
        public Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => throw RejectNativeOp(nameof(CopyWithProgressAsync));
        public string GetParentPath(string path) => string.Empty;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [];
        public string HomeDirectory => "/virtual-test-home";
        public string RootDirectory => "/";
        public string TrashDirectory => "/virtual-test-trash";
        public Task DeletePermanentlyAsync(string path) => throw RejectNativeOp(nameof(DeletePermanentlyAsync));
        public Task EmptyTrashAsync() => throw RejectNativeOp(nameof(EmptyTrashAsync));
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => throw RejectNativeOp(nameof(MoveWithProgressAsync));
    }

    // ── Test 1: Real AwModalHost text prompt, old face name, inline empty validation, trim & shared RenameEntryAsync ──

    [Fact]
    public async Task InlineCommit_UsesSharedPersonRenameWithoutModalOrNativeFileOps_RejectsStaleSnapshot()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(7, "Alice");
        var path = harness.FileList.CurrentPath;
        Assert.False(await AwAiFaceRenameDialog.CommitInlineAsync(harness.FileList, path, entry, "  Alice  "));
        Assert.Empty(harness.AiService.RenameCalls);
        Assert.True(await AwAiFaceRenameDialog.CommitInlineAsync(harness.FileList, path, entry, "  Renamed Person  "));
        Assert.Equal((7, "Renamed Person"), Assert.Single(harness.AiService.RenameCalls));
        Assert.Empty(AwModalHost.Snapshot());
        Assert.Equal("Renamed Person", harness.FileList.Entries[0].Name);
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);
        Assert.False(await AwAiFaceRenameDialog.CommitInlineAsync(harness.FileList, path, entry, "Stale"));
        Assert.Single(harness.AiService.RenameCalls);
        Assert.Empty(AwModalHost.Snapshot());
    }

    [Fact]
    public async Task RealModal_PrepopulatesOldName_ValidatesNonEmptyInline_TrimsAndRenamesViaSharedVm()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(7, "Alice");

        var showTask = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);

        Assert.True(AwAiFaceRenameDialog.IsActiveAttempt);
        var modal = Assert.Single(AwModalHost.Snapshot());
        var content = Assert.IsAssignableFrom<Component>(modal.ContentFactory(() => AwModalHost.Close(modal.Id)));

        var initialTree = BuildNode(content);
        var input = FindSingleInput(initialTree);
        Assert.Equal("Alice", input.Value);

        // Whitespace-only submit keeps the single modal open with inline validation and no mutation
        input.OnInput!(new InputEvent("input", "   "));
        Click(FindClickableByText(initialTree, "保存"));

        Assert.False(showTask.IsCompleted);
        Assert.Single(AwModalHost.Snapshot());
        Assert.Contains("名称不能为空", CollectTexts(BuildNode(content)));
        Assert.Empty(harness.AiService.RenameCalls);
        Assert.Equal("Alice", harness.FileList.Entries[0].Name);

        // Enter on empty text also stays inside the same modal without opening a second modal
        var errorTree = BuildNode(content);
        var errorInput = FindSingleInput(errorTree);
        errorInput.OnKeyDown!(MakeKeyEvent("Enter"));
        Assert.False(showTask.IsCompleted);
        Assert.Single(AwModalHost.Snapshot());
        Assert.Empty(harness.AiService.RenameCalls);

        // Valid name with surrounding spaces trims and delegates only to shared FileListViewModel.RenameEntryAsync
        errorInput.OnInput!(new InputEvent("input", "  Alice Chen  "));
        errorInput.OnSubmit!(default!);

        var renamed = await showTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(renamed);
        Assert.False(AwAiFaceRenameDialog.IsActiveAttempt);
        Assert.Empty(AwModalHost.Snapshot());

        var call = Assert.Single(harness.AiService.RenameCalls);
        Assert.Equal((7, "Alice Chen"), call);
        Assert.Equal("Alice Chen", harness.FileList.Entries[0].Name);
        Assert.Equal($"{VirtualPath.AiFacePrefix}7", harness.FileList.Entries[0].FullPath);
        Assert.Equal("Alice Chen", Assert.Single(harness.FileList.SelectedEntries).Name);
        Assert.Equal("Alice Chen", harness.AiVm.FaceClusters[0].DisplayName);
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);

        var toasts = ToastManager.Snapshot();
        Assert.Contains(toasts, t => t.Kind == "success" && t.Message.Contains("Alice Chen", StringComparison.Ordinal));
        Assert.DoesNotContain(toasts, t => t.Kind == "error");
    }

    // ── Test 2: Cancel button, Escape key, and backdrop/close dismiss leave state untouched ──

    [Fact]
    public async Task RealModal_CancelEscapeAndDismiss_CauseNoMutationAndNoToast()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(11, "Bob");

        // A: Cancel button
        var taskCancel = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        var modalA = Assert.Single(AwModalHost.Snapshot());
        var contentA = Assert.IsAssignableFrom<Component>(modalA.ContentFactory(() => AwModalHost.Close(modalA.Id)));
        var treeA = BuildNode(contentA);
        FindSingleInput(treeA).OnInput!(new InputEvent("input", "ShouldNotSave"));
        Click(FindClickableByText(treeA, "取消"));

        Assert.False(await taskCancel.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(AwModalHost.Snapshot());

        // B: Escape key on input
        var taskEsc = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        var modalB = Assert.Single(AwModalHost.Snapshot());
        var contentB = Assert.IsAssignableFrom<Component>(modalB.ContentFactory(() => AwModalHost.Close(modalB.Id)));
        var treeB = BuildNode(contentB);
        FindSingleInput(treeB).OnKeyDown!(MakeKeyEvent("Escape"));

        Assert.False(await taskEsc.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(AwModalHost.Snapshot());

        // C: Host dismiss (backdrop / close button)
        var taskDismiss = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        Assert.Single(AwModalHost.Snapshot());
        AwModalHost.DismissTop();

        Assert.False(await taskDismiss.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Empty(AwModalHost.Snapshot());

        Assert.Empty(harness.AiService.RenameCalls);
        Assert.Equal("Bob", harness.FileList.Entries[0].Name);
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);
        Assert.Empty(ToastManager.Snapshot());
    }

    // ── Test 3: One modal per attempt prevents concurrent stacked modals and recovers cleanly ──

    [Fact]
    public async Task OneModalPerAttempt_BlocksConcurrentReentry_AndAllowsSubsequentAttempt()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(3, "Carol");

        var firstTask = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        Assert.Single(AwModalHost.Snapshot());

        var secondResult = await AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        Assert.False(secondResult);
        Assert.Single(AwModalHost.Snapshot());

        AwModalHost.DismissTop();
        Assert.False(await firstTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(AwAiFaceRenameDialog.IsActiveAttempt);
        Assert.Empty(AwModalHost.Snapshot());

        AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("Carol II");
        var thirdResult = await AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        Assert.True(thirdResult);
        Assert.Equal("Carol II", harness.FileList.Entries[0].Name);
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);
    }

    // ── Test 4: Strict entry & owner guards block non-face, malformed key, mismatched path, browse-only, and disposed ──

    [Fact]
    public async Task Guards_RejectNonFaceMalformedKeyMismatchedPathMissingEntryBrowseOnlyAndDisposed()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        var upgradeRequests = new List<PremiumFeature>();
        void OnUpgrade(PremiumFeature f) => upgradeRequests.Add(f);
        FeatureAccess.UpgradeRequested += OnUpgrade;

        try
        {
            var promptCalls = 0;
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) =>
            {
                Interlocked.Increment(ref promptCalls);
                return Task.FromResult<string?>("Blocked");
            };

            using var harness = new Harness();
            var invalidEntries = new FileSystemEntry[]
            {
                new() { FullPath = "/virtual-test-home/photo.jpg", Name = "photo.jpg", IsVirtual = false },
                new() { FullPath = "/virtual-test-home/folder", Name = "folder", IsDirectory = true, IsVirtual = false },
                new() { FullPath = $"{VirtualPath.AiScenePrefix}beach", Name = "beach", IsDirectory = true, IsVirtual = true, VirtualFolderType = "scene", VirtualFolderKey = "scene:beach" },
                new() { FullPath = $"{VirtualPath.ArchivePrefix}/fake.zip#7", Name = "7", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "7" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}7", Name = "MissingKey", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = null },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}7", Name = "EmptyKey", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}abc", Name = "NonNumeric", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "abc" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}-1", Name = "Negative", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "-1" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}+7", Name = "Signed", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "+7" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}007", Name = "LeadingZero", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "007" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}8", Name = "MismatchedId", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "7" },
                new() { FullPath = $"{VirtualPath.AiFacePrefix}7/extra", Name = "TrailingSegment", IsDirectory = true, IsVirtual = true, VirtualFolderType = "face", VirtualFolderKey = "7" },
            };

            foreach (var bad in invalidEntries)
            {
                harness.FileList.Entries.Add(bad);
                Assert.False(await AwAiFaceRenameDialog.ShowAsync(harness.FileList, bad));
            }

            // Valid face entry not present in owner.Entries
            var orphanFace = CreateFaceEntry(99, "Orphan");
            Assert.False(await AwAiFaceRenameDialog.ShowAsync(harness.FileList, orphanFace));

            // Browse-only owner
            using var browseOnlyHarness = new Harness(browseOnly: true);
            var browseFace = browseOnlyHarness.SeedFace(5, "ReadOnly");
            Assert.False(await AwAiFaceRenameDialog.ShowAsync(browseOnlyHarness.FileList, browseFace));

            // Already-disposed owner
            using var disposedHarness = new Harness();
            var disposedFace = disposedHarness.SeedFace(6, "Gone");
            disposedHarness.FileList.Dispose();
            Assert.False(await AwAiFaceRenameDialog.ShowAsync(disposedHarness.FileList, disposedFace));

            Assert.Equal(0, promptCalls);
            Assert.Empty(AwModalHost.Snapshot());
            Assert.Empty(upgradeRequests);
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Empty(browseOnlyHarness.AiService.RenameCalls);
            Assert.Empty(disposedHarness.AiService.RenameCalls);
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
            Assert.Equal(0, browseOnlyHarness.FileService.NativeFileOpCalls);
            Assert.Equal(0, disposedHarness.FileService.NativeFileOpCalls);
            Assert.Empty(ToastManager.Snapshot());
        }
        finally
        {
            FeatureAccess.UpgradeRequested -= OnUpgrade;
        }
    }

    // ── Test 5: FeatureAccess.TryUse(AiClassification) explicit action gating ──

    [Fact]
    public async Task FeatureAccessDenied_BeforeOrDuringModal_TriggersUpgradeAndBlocksRename()
    {
        using var allowed = CreateAllowedFeatureAccess();
        using var denied = await CreateDeniedFeatureAccessAsync();

        var upgradeRequests = new List<PremiumFeature>();
        void OnUpgrade(PremiumFeature f) => upgradeRequests.Add(f);
        FeatureAccess.UpgradeRequested += OnUpgrade;

        try
        {
            using var harness = new Harness();
            var entry = harness.SeedFace(12, "Dana");

            // A: Denied before opening modal -> explicit TryUse fires once, no modal opened
            FeatureAccess.Current = denied;
            var deniedResult = await AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            Assert.False(deniedResult);
            Assert.Equal(new[] { PremiumFeature.AiClassification }, upgradeRequests);
            Assert.Empty(AwModalHost.Snapshot());
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Empty(ToastManager.Snapshot());

            // B: Allowed on open, revoked before confirm -> TryUse blocks commit and emits no success toast
            upgradeRequests.Clear();
            FeatureAccess.Current = allowed;
            var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => promptTcs.Task;

            var pending = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            FeatureAccess.Current = denied;
            promptTcs.SetResult("Dana Updated");

            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(new[] { PremiumFeature.AiClassification }, upgradeRequests);
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Equal("Dana", harness.FileList.Entries[0].Name);
            Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
        }
        finally
        {
            FeatureAccess.UpgradeRequested -= OnUpgrade;
        }
    }

    // ── Test 6: Stale target revalidation after modal (navigated, removed, replaced, disposed) ──

    [Fact]
    public async Task StaleTargetAfterModal_NavigatedRemovedReplacedOrDisposed_ReportsFailureWithoutMutationOrSuccessToast()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;

        // A: Owner navigated away while modal was open
        {
            ClearToasts();
            using var harness = new Harness();
            var entry = harness.SeedFace(21, "Eve");
            var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => promptTcs.Task;

            var pending = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            harness.Navigation.CurrentPath = "/virtual-test-home/Documents";
            promptTcs.SetResult("Eve Renamed");

            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Equal("Eve", harness.FileList.Entries[0].Name);
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
            Assert.Contains("失效", harness.FileList.StatusText);
            Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");
            Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
        }

        // B: Original face entry removed while modal was open
        {
            ClearToasts();
            using var harness = new Harness();
            var entry = harness.SeedFace(22, "Frank");
            var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => promptTcs.Task;

            var pending = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            harness.FileList.Entries.Remove(entry);
            promptTcs.SetResult("Frank Renamed");

            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
            Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");
            Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
        }

        // C: Original entry identity replaced by a new instance (e.g. concurrent refresh/rename) while modal was open
        {
            ClearToasts();
            using var harness = new Harness();
            var entry = harness.SeedFace(23, "Grace");
            var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => promptTcs.Task;

            var pending = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            harness.FileList.Entries[0] = CreateFaceEntry(23, "Grace Concurrent");
            promptTcs.SetResult("Grace Stale");

            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Equal("Grace Concurrent", harness.FileList.Entries[0].Name);
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
            Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");
            Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
        }

        // D: Owner disposed while modal was open
        {
            ClearToasts();
            using var harness = new Harness();
            var entry = harness.SeedFace(24, "Heidi");
            var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => promptTcs.Task;

            var pending = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
            harness.FileList.Dispose();
            promptTcs.SetResult("Heidi Stale");

            Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Empty(harness.AiService.RenameCalls);
            Assert.Equal(0, harness.FileService.NativeFileOpCalls);
            Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");
            Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
        }
    }

    // ── Test 7: Off-context async modal completion marshals back to UI dispatcher before revalidation & rename ──

    [Fact]
    public async Task OffContextPromptCompletion_MarshalsBackToUiDispatcherBeforeCommit()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(31, "Ivan");

        var inUiDispatch = 0;
        var dispatchCount = 0;
        var renameRanOnUiDispatcher = false;
        var promptStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        AwAiFaceRenameDialog.UiDispatchOverrideForTests = async work =>
        {
            Interlocked.Increment(ref dispatchCount);
            Interlocked.Increment(ref inUiDispatch);
            try
            {
                await work().ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref inUiDispatch);
            }
        };

        harness.AiService.OnSetClusterName = (_, _) =>
        {
            renameRanOnUiDispatcher = Volatile.Read(ref inUiDispatch) > 0;
            return Task.CompletedTask;
        };

        // Complete the prompt on a ThreadPool thread with no SynchronizationContext after initial UI dispatch exits.
        AwAiFaceRenameDialog.PromptOverrideForTests = (initial, _, _) =>
        {
            Assert.Equal("Ivan", initial);
            promptStarted.TrySetResult(true);
            return Task.Run(async () =>
            {
                await releasePrompt.Task.ConfigureAwait(false);
                SynchronizationContext.SetSynchronizationContext(null);
                await Task.Yield();
                return (string?)"  Ivan Petrov  ";
            });
        };

        var showTask = AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry);
        await promptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref inUiDispatch));
        releasePrompt.TrySetResult(true);

        var result = await showTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result);
        Assert.Equal(2, dispatchCount);
        Assert.True(renameRanOnUiDispatcher);
        Assert.Equal((31, "Ivan Petrov"), Assert.Single(harness.AiService.RenameCalls));
        Assert.Equal("Ivan Petrov", harness.FileList.Entries[0].Name);
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);
    }

    // ── Test 8: Empty prompt override & backend failure report failure without second modal or success toast ──

    [Fact]
    public async Task EmptyPromptOverrideAndAiServiceFailure_NeverOpenSecondModalOrShowSuccessToast()
    {
        using var allowed = CreateAllowedFeatureAccess();
        FeatureAccess.Current = allowed;
        using var harness = new Harness();
        var entry = harness.SeedFace(42, "Judy");

        // A: Empty/whitespace response from prompt override -> rejected without reopening modal
        var promptCalls = 0;
        AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) =>
        {
            Interlocked.Increment(ref promptCalls);
            return Task.FromResult<string?>("   \t  ");
        };

        Assert.False(await AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry));
        Assert.Equal(1, promptCalls);
        Assert.Empty(harness.AiService.RenameCalls);
        Assert.Equal("Judy", harness.FileList.Entries[0].Name);
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");

        // B: Underlying IAiTagService throws -> caught, error reported, no success toast, entry unchanged
        ClearToasts();
        harness.AiService.OnSetClusterName = (_, _) => throw new InvalidOperationException("fake index unavailable");
        AwAiFaceRenameDialog.PromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("Judy Updated");

        Assert.False(await AwAiFaceRenameDialog.ShowAsync(harness.FileList, entry));
        Assert.Equal("Judy", harness.FileList.Entries[0].Name);
        Assert.Contains("fake index unavailable", harness.FileList.StatusText);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error" && t.Message.Contains("fake index unavailable", StringComparison.Ordinal));
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "success");
        Assert.Equal(0, harness.FileService.NativeFileOpCalls);
    }
}
