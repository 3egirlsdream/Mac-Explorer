using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiTextWorkspaceParityTests
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class FakeFileService : IFileService
    {
        private readonly Dictionary<string, FileSystemEntry> _entries = new(StringComparer.Ordinal);

        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/";
        public string TrashDirectory => "/virtual/trash";

        public void AddFile(string path, string name, long size = 1024)
        {
            _entries[path] = new FileSystemEntry
            {
                FullPath = path,
                Name = name,
                IsDirectory = false,
                Size = size,
                Extension = System.IO.Path.GetExtension(name),
                LastModified = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc),
                Created = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc)
            };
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

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult(_entries.TryGetValue(path, out var entry) ? entry : null);

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_entries.ContainsKey(path));

        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => System.IO.Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => $"{directory.TrimEnd('/')}/{name}";
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    private sealed class FakeAiTagService : IAiTagService
    {
        public List<AiCategory> PopularTextTags { get; set; } = [];
        public List<FaceCluster> FaceClusters { get; set; } = [];
        public Dictionary<string, IReadOnlyList<string>> SearchResults { get; } = new(StringComparer.Ordinal);
        public List<string> SearchQueries { get; } = [];
        public int PopularTagLoadCount { get; private set; }
        public Func<string, Task<IReadOnlyList<string>>>? OnSearchByTagAsync { get; set; }

        public Task<bool> IsFileAnalyzedAsync(string filePath, long fileModifiedTicks, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<(string Path, long ModifiedTicks)>> GetUnanalyzedFilesAsync(IReadOnlyList<string> filePaths, IReadOnlyList<long> modifiedTicks, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<(string, long)>>([]);
        public Task<IReadOnlyList<string>> GetAnalyzedPathsInDirectoryAsync(string parentPath, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task SaveAnalysisResultAsync(string filePath, long fileModifiedTicks, ImageAnalysisResult result, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAnalysisForFileAsync(string filePath) => Task.CompletedTask;
        public Task DeleteAnalysisForFilesAsync(IReadOnlyList<string> filePaths) => Task.CompletedTask;
        public Task DeleteAnalysisForPathPrefixAsync(string pathPrefix) => Task.CompletedTask;
        public Task UpdateFilePathAsync(string oldPath, string newPath) => Task.CompletedTask;
        public Task<IReadOnlyList<AiTag>> GetTagsForFileAsync(string filePath, bool includeText = true) => Task.FromResult<IReadOnlyList<AiTag>>([]);

        public async Task<IReadOnlyList<string>> SearchByTagAsync(string tagValue, string? tagType = null, int limit = 200)
        {
            SearchQueries.Add(tagValue);
            if (OnSearchByTagAsync != null)
                return await OnSearchByTagAsync(tagValue).ConfigureAwait(false);
            return SearchResults.TryGetValue(tagValue, out var paths) ? paths : [];
        }

        public Task<IReadOnlyList<AiCategory>> SearchCategoriesAsync(string query, int limit = 5)
            => Task.FromResult<IReadOnlyList<AiCategory>>([]);

        public Task<IReadOnlyList<AiCategory>> GetPopularTextTagsAsync(int limit = 40, int minLength = 2)
        {
            PopularTagLoadCount++;
            return Task.FromResult<IReadOnlyList<AiCategory>>(PopularTextTags.ToArray());
        }

        public Task<IReadOnlyList<FaceCluster>> GetAllFaceClustersAsync()
            => Task.FromResult<IReadOnlyList<FaceCluster>>(FaceClusters.ToArray());

        public Task<IReadOnlyList<string>> GetFilePathsForClusterAsync(int clusterId) => Task.FromResult<IReadOnlyList<string>>([]);
        public List<(int Id, string Name)> RenameCalls { get; } = [];
        public Task SetClusterNameAsync(int clusterId, string name)
        {
            RenameCalls.Add((clusterId, name));
            return Task.CompletedTask;
        }
        public Task MergeClustersAsync(int targetClusterId, int sourceClusterId) => Task.CompletedTask;
        public Task RunClusteringAsync(float distanceThreshold = 0.5f) => Task.CompletedTask;
        public Task<IReadOnlyList<AiCategory>> GetCategoriesByTypeAsync(string tagType) => Task.FromResult<IReadOnlyList<AiCategory>>([]);
        public Task<IReadOnlyList<string>> GetAllTagTypesAsync() => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<IReadOnlyList<string>> GetFilePathsForCategoryAsync(string tagType, string tagValue) => Task.FromResult<IReadOnlyList<string>>([]);
        public void Dispose() { }
    }

    private sealed class FakePageSearchTarget : MainShellView.IPageSearchTarget
    {
        public string CurrentPath { get; set; } = VirtualPath.AiPeople;
        public bool IsSearchMode { get; set; }
        public string SearchQuery { get; set; } = string.Empty;
        public string SearchScopeSummary { get; set; } = string.Empty;
        public string SearchScopePath { get; set; } = string.Empty;
        public bool IsHomePage { get; set; }
        public bool IsAiTextSearchPage { get; set; }
        public bool IsAiView { get; set; }
        public bool IsCustomWorkspacePage => IsHomePage || IsAiTextSearchPage;
        public Task ExecuteSearchAsync(string query) => Task.CompletedTask;
        public Task ExitSearchAsync() => Task.CompletedTask;
    }

    private static (FileListViewModel FileList, FakeAiTagService AiService, FakeFileService FileService) CreateFileList()
    {
        var files = new FakeFileService();
        files.AddFile("/virtual/docs/invoice.pdf", "invoice.pdf", 2048);
        files.AddFile("/virtual/docs/contract.pdf", "contract.pdf", 4096);

        var aiSvc = new FakeAiTagService
        {
            PopularTextTags =
            [
                new AiCategory { TagType = "text", TagValue = "发票", FileCount = 3 },
                new AiCategory { TagType = "text", TagValue = "合同", FileCount = 2 }
            ],
            FaceClusters =
            [
                new FaceCluster { Id = 1, DisplayName = "Alice", FaceCount = 4 }
            ]
        };
        aiSvc.SearchResults["发票"] = ["/virtual/docs/invoice.pdf"];
        aiSvc.SearchResults["合同"] = ["/virtual/docs/contract.pdf"];

        var nav = new NavigationViewModel(files);
        var ops = new FileOpsViewModel(fileService: files);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var aiVm = new AiViewModel(aiTagService: aiSvc, fileService: files, isAnalysisSupported: true);
        var pinned = new PinnedFoldersViewModel();
        var sortFilter = new SortFilterViewModel();
        var fl = new FileListViewModel(nav, ops, search, archive, aiVm, pinned, sortFilter, files);
        return (fl, aiSvc, files);
    }

    private static IEnumerable<Node> Walk(Node node)
    {
        yield return node;
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var nested in Walk(child))
                    yield return nested;
            }
        }
    }

    private static string ExtractSpanText(Span span)
        => string.Concat(span.Children.Select(n => n switch
        {
            TextNode text => text.Text,
            Text text => text.Content,
            Span nested => ExtractSpanText(nested),
            _ => string.Empty
        }));

    [Fact]
    public async Task Chrome_TokensEnterEscClearRefreshAndChipClick_UseSharedFileListApis()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        var (fl, aiSvc, _) = CreateFileList();
        try
        {
            await fl.NavigateToAsync(VirtualPath.AiTextSearch);

            var stateChanges = 0;
            var interacts = 0;
            var chrome = new AiTextSearchChromeView(
                fl,
                onBeforeInteract: () => interacts++,
                onStateChanged: () => stateChanges++)
            {
                PostToUiForTesting = action => action()
            };
            chrome.MountForTesting();

            // Initial build: 32px searchbox, 16px search icon, 14px refresh icon, no clear button, popular chips rendered.
            var initialTree = chrome.BuildForTests();
            var initialNodes = Walk(initialTree).ToArray();
            var searchBox = Assert.Single(initialNodes.OfType<Div>(), d => d.Class.Text == "ai-text-chrome-search-box");
            var searchIcon = Assert.Single(searchBox.Children.OfType<Image>());
            Assert.True(searchIcon.Width == 16f);
            Assert.Single(initialNodes.OfType<Input>(), i => i.Key == "ai-text-search-input");
            Assert.DoesNotContain(initialNodes, n => n.Key == "ai-text-clear-btn");

            var refreshBtn = Assert.Single(initialNodes.OfType<Div>(), d => d.Key == "ai-text-refresh-btn");
            var refreshIcon = Assert.Single(Walk(refreshBtn).OfType<Image>());
            Assert.True(refreshIcon.Width == 14f);

            var chips = initialNodes.OfType<Div>().Where(d => !string.IsNullOrEmpty(d.Attributes["data-token-value"])).ToArray();
            Assert.Equal(2, chips.Length);
            Assert.Equal("发票", chips[0].Attributes["data-token-value"]);
            Assert.Contains(Walk(chips[0]).OfType<Span>(), s => s.Class.Text == "tag-count" && ExtractSpanText(s) == "3");
            Assert.DoesNotContain(initialNodes, n => n.Key == "ai-text-empty-state");
            Assert.False(AiTextSearchChromeView.ShouldShowResults(fl));

            // Typing updates draft and shows Clear button without searching yet.
            chrome.HandleInput("  发票  ");
            Assert.Empty(aiSvc.SearchQueries);
            var afterTyping = Walk(chrome.BuildForTests()).ToArray();
            Assert.Contains(afterTyping, n => n.Key == "ai-text-clear-btn");

            // IME composing Enter does not search; Space stops propagation without searching.
            chrome.HandleKeyDown("Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: true, null, null);
            Assert.Empty(aiSvc.SearchQueries);
            var spaceStopped = false;
            chrome.HandleKeyDown(" ", PhysicalKey.Space, KeyModifiers.None, isComposing: false, null, () => spaceStopped = true);
            Assert.True(spaceStopped);
            Assert.Empty(aiSvc.SearchQueries);

            // Enter followed by OnSubmit executes SearchAiTagsAsync once.
            var enterPrevented = false;
            var enterStopped = false;
            chrome.HandleKeyDown("Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: false,
                () => enterPrevented = true, () => enterStopped = true);
            chrome.HandleSubmit();
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);

            Assert.True(enterPrevented);
            Assert.True(enterStopped);
            Assert.Single(aiSvc.SearchQueries);
            Assert.Equal("发票", aiSvc.SearchQueries[0]);
            Assert.Equal("发票", fl.CurrentTextSearchQuery);
            Assert.Single(fl.Entries);
            Assert.True(AiTextSearchChromeView.ShouldShowResults(fl));
            Assert.True(stateChanges > 0);
            Assert.True(interacts > 0);

            // When real results are active, chrome hides TokenView and keeps clear button visible.
            var resultsTree = Walk(chrome.BuildForTests()).ToArray();
            Assert.DoesNotContain(resultsTree, n => n.Key == "ai-text-token-view");
            var clearBtn = Assert.Single(resultsTree.OfType<Div>(), d => d.Key == "ai-text-clear-btn");

            // Clear button resets draft, calls ClearTextSearchQuery + RefreshAsync, and restores tokens.
            var loadsBeforeClear = aiSvc.PopularTagLoadCount;
            clearBtn.OnClick?.Invoke(null!);
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);

            Assert.Equal(string.Empty, chrome.CurrentDraft);
            Assert.Null(fl.CurrentTextSearchQuery);
            Assert.Empty(fl.Entries);
            Assert.True(aiSvc.PopularTagLoadCount > loadsBeforeClear);
            Assert.False(AiTextSearchChromeView.ShouldShowResults(fl));

            // Clicking a popular chip populates draft and searches via shared FileListViewModel.
            var restoredTree = Walk(chrome.BuildForTests()).ToArray();
            var contractChip = Assert.Single(restoredTree.OfType<Div>(), d => d.Attributes["data-token-value"] == "合同");
            contractChip.OnClick?.Invoke(null!);
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);

            Assert.Equal("合同", chrome.CurrentDraft);
            Assert.Equal("合同", fl.CurrentTextSearchQuery);
            Assert.Single(fl.Entries);
            Assert.Equal("contract.pdf", fl.Entries[0].Name);

            // Escape inside input clears search and restores tokens.
            var escPrevented = false;
            chrome.HandleKeyDown("Escape", PhysicalKey.Escape, KeyModifiers.None, isComposing: false,
                () => escPrevented = true, null);
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);
            Assert.True(escPrevented);
            Assert.Null(fl.CurrentTextSearchQuery);
            Assert.Empty(fl.Entries);

            // Refresh button invokes RefreshAsync and picks up newly available popular tokens.
            aiSvc.PopularTextTags.Add(new AiCategory { TagType = "text", TagValue = "收据", FileCount = 1 });
            var refreshBtnNow = Assert.Single(Walk(chrome.BuildForTests()).OfType<Div>(), d => d.Key == "ai-text-refresh-btn");
            refreshBtnNow.OnClick?.Invoke(null!);
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);
            Assert.Contains(fl.TextTokens, t => t.TagValue == "收据" && t.FileCount == 1);

            // FocusSearchBox is safe when unmounted.
            chrome.UnmountForTesting();
            chrome.FocusSearchBox();
        }
        finally
        {
            fl.Dispose();
        }
    }

    [Fact]
    public async Task Chrome_NoContentAndNoMatchEmptyStates_MatchLegacyParity()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        var (fl, aiSvc, _) = CreateFileList();
        try
        {
            aiSvc.PopularTextTags.Clear();
            await fl.NavigateToAsync(VirtualPath.AiTextSearch);

            var chrome = new AiTextSearchChromeView(fl) { PostToUiForTesting = action => action() };
            chrome.MountForTesting();

            // 0 tokens + AI enabled -> localized no-content state.
            fl.IsAiAnalysisEnabled = true;
            var emptyEnabledNodes = Walk(chrome.BuildForTests()).ToArray();
            var emptyState = Assert.Single(emptyEnabledNodes.OfType<Div>(), d => d.Key == "ai-text-empty-state");
            Assert.Equal("no-content", emptyState.Attributes["data-empty-kind"]);
            var enabledHint = Assert.Single(emptyEnabledNodes.OfType<Span>(), s => s.Key == "ai-text-empty-hint");
            Assert.Equal(
                LocalizationText.Get("浏览包含图片与 PDF 的文件夹，完成识别后可在这里搜索文字"),
                ExtractSpanText(enabledHint));

            // 0 tokens + AI disabled -> disabled hint.
            fl.IsAiAnalysisEnabled = false;
            var disabledHint = Assert.Single(Walk(chrome.BuildForTests()).OfType<Span>(), s => s.Key == "ai-text-empty-hint");
            Assert.Equal(
                LocalizationText.Get("AI 智能分析已关闭，可在设置中开启后浏览包含图片与 PDF 的文件夹"),
                ExtractSpanText(disabledHint));

            // Committed search with 0 matches -> still hides results surface and shows localized no-match state.
            chrome.HandleInput("完全不存在");
            chrome.HandleKeyDown("Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: false, null, null);
            await (chrome.InFlightOperationForTests ?? Task.CompletedTask);

            Assert.Equal("完全不存在", fl.CurrentTextSearchQuery);
            Assert.Empty(fl.Entries);
            Assert.False(AiTextSearchChromeView.ShouldShowResults(fl));

            var noMatchNodes = Walk(chrome.BuildForTests()).ToArray();
            var noMatchState = Assert.Single(noMatchNodes.OfType<Div>(), d => d.Key == "ai-text-empty-state");
            Assert.Equal("no-match", noMatchState.Attributes["data-empty-kind"]);
            var noMatchTitle = Assert.Single(noMatchNodes.OfType<Span>(), s => s.Key == "ai-text-empty-title");
            var noMatchHint = Assert.Single(noMatchNodes.OfType<Span>(), s => s.Key == "ai-text-empty-hint");
            Assert.Equal(LocalizationText.Get("未找到匹配结果"), ExtractSpanText(noMatchTitle));
            Assert.Equal(LocalizationText.Get("试试其他关键词"), ExtractSpanText(noMatchHint));
            Assert.Contains(noMatchNodes, n => n.Key == "ai-text-clear-btn");

            chrome.UnmountForTesting();
        }
        finally
        {
            fl.Dispose();
        }
    }

    [Fact]
    public async Task Chrome_GenerationOwnerSwitchAndUnmount_IgnoreStaleCompletions()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        var (fl1, aiSvc1, _) = CreateFileList();
        var (fl2, _, _) = CreateFileList();
        try
        {
            await fl1.NavigateToAsync(VirtualPath.AiTextSearch);
            await fl2.NavigateToAsync(VirtualPath.AiTextSearch);

            var gate1 = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            aiSvc1.OnSearchByTagAsync = _ => gate1.Task;

            var notifications = 0;
            var chrome = new AiTextSearchChromeView(fl1, onStateChanged: () => notifications++)
            {
                PostToUiForTesting = action => action()
            };
            chrome.MountForTesting();

            // Start slow search on fl1, then immediately switch owner to fl2 before it resolves.
            chrome.HandleInput("发票");
            chrome.HandleKeyDown("Enter", PhysicalKey.Enter, KeyModifiers.None, isComposing: false, null, null);
            var slowTask = chrome.InFlightOperationForTests!;
            var genBeforeSwitch = chrome.OperationGenerationForTests;

            chrome.AdoptPropsForTesting(new AiTextSearchChromeView(fl2, onStateChanged: () => notifications++));
            Assert.True(chrome.OperationGenerationForTests > genBeforeSwitch);
            Assert.Equal(string.Empty, chrome.CurrentDraft);

            var notificationsAfterSwitch = notifications;
            gate1.SetResult(["/virtual/docs/invoice.pdf"]);
            await slowTask;

            // Stale completion from fl1 must not overwrite fl2's draft or fire stale notifications.
            Assert.Equal(string.Empty, chrome.CurrentDraft);
            Assert.Equal(notificationsAfterSwitch, notifications);

            // Unmount also invalidates any in-flight generation.
            chrome.UnmountForTesting();
            Assert.True(chrome.OperationGenerationForTests > genBeforeSwitch + 1);
        }
        finally
        {
            fl1.Dispose();
            fl2.Dispose();
        }
    }

    [Fact]
    public async Task MainShell_AiTextSearch_MountsNarrowChrome_SharedFileSurface_AndStatusBar_AndPreservesNonTextAi()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        var (fl, aiService, _) = CreateFileList();
        var vm = new MainWindowViewModel(fl);
        var shell = new MainShellView(
            vm,
            new EmptyServiceProvider(),
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: VirtualPath.Home,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            // 1. Text AI route -> Page="Ai", narrow chrome + status bar, NO nav/toolbar/info/results before search.
            await fl.NavigateToAsync(VirtualPath.AiTextSearch);
            Assert.Equal("Ai", shell.ActivePageForTests);
            var tabItemMethod = typeof(MainShellView).GetMethod("BuildTabItems", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var activeItem = Assert.Single(((IReadOnlyList<ChromiumTabItem>)tabItemMethod.Invoke(shell, null)!).Where(t => t.IsActive));
            Assert.Equal(LocalizationText.Get("ui.196"), activeItem.Title);
            Assert.Equal(MacExplorer.Assets.Icons.Search, activeItem.IconPath);

            var beforeNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.Single(beforeNodes.OfType<AiTextSearchChromeView>());
            Assert.DoesNotContain(beforeNodes, n => n is AiSearchView);
            Assert.DoesNotContain(beforeNodes, n => n is FinderToolbarView);
            Assert.DoesNotContain(beforeNodes, n => n is BreadcrumbBarView);
            Assert.DoesNotContain(beforeNodes, n => n is Div d && d.Class.Text == "nav-row");
            Assert.DoesNotContain(beforeNodes, n => n is FastFileListView or MillerColumnsView or FileGalleryView);
            Assert.DoesNotContain(beforeNodes, n => n is InfoPanelView);
            Assert.Single(beforeNodes.OfType<WorkspaceStatusBarView>());

            // 2. Commit search with results & try enabling InfoPanel -> shared file surface mounts with allowInfoPanel=false.
            fl.IsInfoPanelVisible = true;
            await fl.SearchAiTagsAsync("发票");
            Assert.True(AiTextSearchChromeView.ShouldShowResults(fl));

            // List view -> FileListHeaderView + FastFileListView + WorkspaceStatusBarView, no InfoPanelView/FinderToolbarView.
            fl.SetViewMode(ViewMode.List);
            var listNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.Single(listNodes.OfType<AiTextSearchChromeView>());
            Assert.Single(listNodes.OfType<FileListHeaderView>());
            var fastList = Assert.Single(listNodes.OfType<FastFileListView>());
            Assert.Equal(ViewMode.List, fastList.Mode);
            Assert.Single(fastList.Entries);
            Assert.Equal("invoice.pdf", fastList.Entries[0].Name);
            Assert.DoesNotContain(listNodes, n => n is InfoPanelView);
            Assert.DoesNotContain(listNodes, n => n is FinderToolbarView);
            Assert.Single(listNodes.OfType<WorkspaceStatusBarView>());

            // Real selection callback on shared FastFileListView updates shell selection.
            fastList.OnSelect?.Invoke(fastList.Entries[0], false);
            Assert.Equal("/virtual/docs/invoice.pdf", shell.SelectedEntryForTests?.FullPath);

            // Grid view -> FastFileListView(Grid) without header.
            fl.SetViewMode(ViewMode.Grid);
            var gridNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.DoesNotContain(gridNodes, n => n is FileListHeaderView);
            Assert.Equal(ViewMode.Grid, Assert.Single(gridNodes.OfType<FastFileListView>()).Mode);
            Assert.DoesNotContain(gridNodes, n => n is InfoPanelView);

            // Column view -> MillerColumnsView, no InfoPanelView.
            fl.SetViewMode(ViewMode.Column);
            var colNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.Single(colNodes.OfType<MillerColumnsView>());
            Assert.DoesNotContain(colNodes, n => n is InfoPanelView);

            // Gallery view -> FileGalleryView, no InfoPanelView.
            fl.SetViewMode(ViewMode.Gallery);
            var galNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.Single(galNodes.OfType<FileGalleryView>());
            Assert.DoesNotContain(galNodes, n => n is InfoPanelView);

            // 3. Non-text AI (People) remains on canonical Files route with nav/toolbar and allowInfoPanel=false.
            fl.SetViewMode(ViewMode.List);
            await fl.NavigateToAsync(VirtualPath.AiPeople);
            Assert.Equal("Files", shell.ActivePageForTests);
            var peopleNodes = Walk(shell.BuildForTests()).ToArray();
            Assert.DoesNotContain(peopleNodes, n => n is AiTextSearchChromeView);
            Assert.Single(peopleNodes.OfType<FinderToolbarView>());
            Assert.Single(peopleNodes.OfType<FastFileListView>());
            Assert.DoesNotContain(peopleNodes, n => n is InfoPanelView);
            Assert.Single(peopleNodes.OfType<WorkspaceStatusBarView>());

            // Explicit production file-list rename route uses inline pending path, not a modal.
            var peopleList = Assert.Single(peopleNodes.OfType<FastFileListView>());
            var person = Assert.Single(peopleList.Entries);
            Assert.True(person.IsVirtual);
            peopleList.OnRename?.Invoke(person);
            var renameList = Assert.Single(Walk(shell.BuildForTests()).OfType<FastFileListView>());
            Assert.Equal(person.FullPath, renameList.PendingRenamePath);
            renameList.OnRenameCommitted?.Invoke(person, "Alice Updated");
            for (var i = 0; i < 100 && fl.Entries.FirstOrDefault()?.Name != "Alice Updated"; i++) await Task.Delay(10);
            Assert.Equal((1, "Alice Updated"), Assert.Single(aiService.RenameCalls));
            Assert.Equal("Alice Updated", Assert.Single(fl.Entries).Name);
            Assert.Empty(AwModalHost.Snapshot());
        }
        finally
        {
            shell.DisposeSessionForTests();
            fl.Dispose();
            App.ResetSessionStateForTests();
        }
    }

    [Fact]
    public async Task PageSearchAndGlobalKeyboard_RouteNonTextAiCorrectly_GuardCmdL_AndScopeFileShortcuts()
    {
        // 1. PageSearchController must NOT treat non-text AI (IsAiView=true, IsAiTextSearchPage=false) as text AI search.
        var aiFocusCalls = 0;
        var fileInputFocusCalls = 0;
        var page = "Files";
        var target = new FakePageSearchTarget
        {
            CurrentPath = VirtualPath.AiPeople,
            IsAiView = true,
            IsAiTextSearchPage = false
        };
        var controller = new MainShellView.PageSearchController(
            getActivePage: () => page,
            getActiveTarget: () => target,
            isNavCompact: () => false,
            invalidate: () => { },
            runTask: _ => { },
            focusHomeOmnibox: () => { },
            focusAiSearchBox: () => aiFocusCalls++,
            requestFocusInput: _ => fileInputFocusCalls++,
            cancelPendingInputFocus: () => { },
            restoreFileListFocus: _ => { });

        controller.TogglePageSearch();
        Assert.Equal(0, aiFocusCalls);
        Assert.Equal(1, fileInputFocusCalls);

        page = "Ai";
        target.CurrentPath = VirtualPath.AiTextSearch;
        target.IsAiTextSearchPage = true;
        controller.TogglePageSearch();
        Assert.Equal(1, aiFocusCalls);
        Assert.Equal(1, fileInputFocusCalls);

        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;

        // 2. MainShellView Cmd+L must not tear down __ai:textsearch, and file keyboard shortcuts only run when results are shown and input is unfocused.
        var (fl, _, _) = CreateFileList();
        var vm = new MainWindowViewModel(fl);
        var shell = new MainShellView(
            vm,
            new EmptyServiceProvider(),
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: VirtualPath.Home,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);

        try
        {
            var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
            await fl.NavigateToAsync(VirtualPath.AiTextSearch);
            fl.SetViewMode(ViewMode.List);
            Assert.Equal("Ai", shell.ActivePageForTests);

            // Cmd+L on AI text search keeps sentinel page and does not increment breadcrumb path edit seq.
            var seqBefore = shell.PathEditRequestSeqForTests;
            shell.HandleGlobalKeyDownForTests("l", primary, isTextInput: false);
            Assert.Equal("Ai", shell.ActivePageForTests);
            Assert.Equal(VirtualPath.AiTextSearch, fl.CurrentPath);
            Assert.Equal(seqBefore, shell.PathEditRequestSeqForTests);

            // Without results, Cmd+2 (ViewMode.Grid) must NOT fire file-list shortcuts.
            Assert.False(AiTextSearchChromeView.ShouldShowResults(fl));
            shell.HandleGlobalKeyDownForTests("2", primary, isTextInput: false);
            Assert.Equal(ViewMode.List, fl.ViewMode);

            // With real results and input NOT focused, Cmd+2 DOES switch ViewMode to Grid.
            await fl.SearchAiTagsAsync("发票");
            Assert.True(AiTextSearchChromeView.ShouldShowResults(fl));
            shell.HandleGlobalKeyDownForTests("2", primary, isTextInput: false);
            Assert.Equal(ViewMode.Grid, fl.ViewMode);

            // When target IS a text input, Cmd+1 does NOT switch ViewMode.
            shell.HandleGlobalKeyDownForTests("1", primary, isTextInput: true);
            Assert.Equal(ViewMode.Grid, fl.ViewMode);

            // Cmd+I does not enable InfoPanel on AI results.
            fl.IsInfoPanelVisible = false;
            fl.SelectEntry(fl.Entries[0]);
            shell.HandleGlobalKeyDownForTests("i", primary, isTextInput: false);
            Assert.False(fl.IsInfoPanelVisible);

            // Normal Files route preserves Cmd+L path-edit behavior.
            await fl.NavigateToAsync(VirtualPath.AiPeople);
            Assert.Equal("Files", shell.ActivePageForTests);
            shell.HandleGlobalKeyDownForTests("l", primary, isTextInput: false);
            Assert.Equal(seqBefore + 1, shell.PathEditRequestSeqForTests);
        }
        finally
        {
            shell.DisposeSessionForTests();
            fl.Dispose();
            App.ResetSessionStateForTests();
        }
    }
}
