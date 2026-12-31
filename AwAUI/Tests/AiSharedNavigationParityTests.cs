using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiSharedNavigationParityTests
{
    private sealed class FakeTrialStore(AppTrialRecord record) : IAppTrialStore
    {
        private AppTrialRecord _record = record;
        public AppTrialRecord LoadOrCreate(DateTimeOffset firstReadyAt) => _record;
        public void Save(AppTrialRecord record) => _record = record;
    }

    private sealed class InMemoryFileService : IFileService
    {
        private readonly Dictionary<string, IReadOnlyList<FileSystemEntry>> _directories;

        public InMemoryFileService(string trashDir, Dictionary<string, IReadOnlyList<FileSystemEntry>> directories)
        {
            TrashDirectory = trashDir;
            _directories = directories;
        }

        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/virtual";
        public string TrashDirectory { get; }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult(_directories.TryGetValue(path, out var entries) ? entries : (IReadOnlyList<FileSystemEntry>)[]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (_directories.TryGetValue(path, out var entries) && entries.Count > 0)
                yield return entries;
            await Task.CompletedTask;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(_directories.ContainsKey(path));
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
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AiNavigationTestScope : IDisposable
    {
        private readonly FeatureAccessService? _previousAccess;
        private readonly bool _previousShuttingDown;
        private readonly List<IDisposable> _disposables = [];
        private readonly List<MainShellView> _shells = [];

        public AiNavigationTestScope()
        {
            _previousAccess = FeatureAccess.Current;
            _previousShuttingDown = App.IsShuttingDown;
            App.IsShuttingDown = false;
            App.ResetSessionStateForTests();
        }

        public FeatureAccessService TrackAccess(FeatureAccessService service)
        {
            _disposables.Add(service);
            FeatureAccess.Current = service;
            return service;
        }

        public (MainShellView Shell, MainWindowViewModel Vm, FileListViewModel FileList) CreateShell(
            string dir,
            params FileSystemEntry[] entries)
        {
            var fs = new InMemoryFileService(dir, new Dictionary<string, IReadOnlyList<FileSystemEntry>>(StringComparer.Ordinal)
            {
                [dir] = entries
            });
            var fl = CreateInMemoryFileList(fs);
            var services = new ServiceCollection()
                .AddTransient(_ => CreateInMemoryFileList(fs))
                .BuildServiceProvider();
            var vm = new MainWindowViewModel(fl);
            var shell = new MainShellView(
                vm,
                services,
                captureDir: null,
                verifyInteractions: false,
                realTestIpcDir: null,
                initialPath: fs.TrashDirectory,
                initialReveal: false,
                allowSessionRestore: false,
                explicitSession: null);

            _shells.Add(shell);
            _disposables.Add(fl);
            _disposables.Add(services);
            return (shell, vm, fl);
        }

        public void Dispose()
        {
            foreach (var shell in _shells)
                shell.DisposeSessionForTests();
            _shells.Clear();

            for (var i = _disposables.Count - 1; i >= 0; i--)
                _disposables[i].Dispose();
            _disposables.Clear();

            App.ResetSessionStateForTests();
            App.IsShuttingDown = _previousShuttingDown;
            FeatureAccess.Current = _previousAccess;
        }
    }

    private static FileSystemEntry MakeFile(string dir, string name) => new()
    {
        Name = name,
        FullPath = $"{dir.TrimEnd('/')}/{name}",
        IsDirectory = false,
        Extension = System.IO.Path.GetExtension(name),
        Size = 128,
        LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        Created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        IconKey = "file"
    };

    private static FileListViewModel CreateInMemoryFileList(InMemoryFileService fileService)
    {
        var nav = new NavigationViewModel(fileService);
        var ops = new FileOpsViewModel(fileService: fileService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var ai = new AiViewModel(isAnalysisSupported: false);
        var pins = new PinnedFoldersViewModel();
        var sortFilter = new SortFilterViewModel();
        return new FileListViewModel(nav, ops, search, archive, ai, pins, sortFilter, fileService);
    }

    private static async Task<FeatureAccessService> CreateFreeAccessAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var expired = new AppTrialRecord(
            now.AddDays(-10),
            now.AddDays(-3),
            SubscriberSeen: false,
            Notices: 0,
            EligibilityConfirmed: true);
        var access = new FeatureAccessService(subscription: null, store: new FakeTrialStore(expired), enabled: true);
        await access.StartAsync();
        Assert.Equal(FeatureAccessState.Free, access.Snapshot.State);
        return access;
    }

    private static IEnumerable<Node> Walk(Node? node)
    {
        if (node == null) yield break;
        yield return node;
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var nested in Walk(child))
                    yield return nested;
            }
        }
        else if (node is AwBackdropGlassSurface glass && glass.Child != null)
        {
            foreach (var nested in Walk(glass.Child))
                yield return nested;
        }
        else if (node is WorkspacePaneGrid grid)
        {
            foreach (var pane in grid.Panes)
            {
                foreach (var nested in Walk(pane))
                    yield return nested;
            }
        }
    }

    private static T GetNonPublicProperty<T>(object target, string propertyName)
        => (T)target.GetType().GetProperty(propertyName, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void InvokeNonPublicVoid(object target, string methodName, params object?[] args)
        => target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(15);
    }

    [Fact]
    public async Task NavigateTo_NonTextAiTopLevelAndDetailPaths_PreserveFullSentinel_AndOnlyTextSearchUsesAiPage()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform)
            return;

        using var scope = new AiNavigationTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/ai-nav-parity";
        var (shell, _, fl) = scope.CreateShell(dir, MakeFile(dir, "sample.jpg"));
        await shell.RestoredFolderTabsTask;
        fl.SetViewMode(ViewMode.List);

        // Top-level non-text AI path -> FileList navigates to sentinel and shell stays on Files workspace.
        InvokeNonPublicVoid(shell, "NavigateTo", VirtualPath.AiPeople);
        await WaitUntilAsync(() => fl.CurrentPath == VirtualPath.AiPeople && !fl.IsDirectoryLoading);
        Assert.Equal(VirtualPath.AiPeople, fl.CurrentPath);
        Assert.True(fl.IsAiView);
        Assert.False(fl.IsAiTextSearchPage);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));
        var peopleNodes = Walk(shell.BuildForTests()).ToList();
        Assert.Single(peopleNodes.OfType<FinderToolbarView>());
        Assert.Single(peopleNodes.OfType<FastFileListView>());
        Assert.Empty(peopleNodes.OfType<AiSearchView>());
        Assert.Empty(peopleNodes.OfType<AiTextSearchChromeView>());

        // Face detail sentinel must be preserved intact (not downgraded to top-level __ai:people).
        var facePath = $"{VirtualPath.AiFacePrefix}42";
        InvokeNonPublicVoid(shell, "NavigateTo", facePath);
        await WaitUntilAsync(() => fl.CurrentPath == facePath && !fl.IsDirectoryLoading);
        Assert.Equal(facePath, fl.CurrentPath);
        Assert.True(fl.IsAiView);
        Assert.False(fl.IsAiTextSearchPage);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        // Tag detail sentinel must also be preserved intact on Files workspace.
        var tagDetailPath = $"{VirtualPath.AiPrefix}scene:beach";
        InvokeNonPublicVoid(shell, "NavigateTo", tagDetailPath);
        await WaitUntilAsync(() => fl.CurrentPath == tagDetailPath && !fl.IsDirectoryLoading);
        Assert.Equal(tagDetailPath, fl.CurrentPath);
        Assert.True(fl.IsAiView);
        Assert.False(fl.IsAiTextSearchPage);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        // Only text search uses the specialized Page = "Ai" view.
        InvokeNonPublicVoid(shell, "NavigateTo", VirtualPath.AiTextSearch);
        await WaitUntilAsync(() => fl.CurrentPath == VirtualPath.AiTextSearch && !fl.IsDirectoryLoading);
        Assert.Equal(VirtualPath.AiTextSearch, fl.CurrentPath);
        Assert.True(fl.IsAiView);
        Assert.True(fl.IsAiTextSearchPage);
        Assert.Equal("Ai", GetNonPublicProperty<string>(shell, "ActivePage"));
        var textNodes = Walk(shell.BuildForTests()).ToList();
        Assert.Empty(textNodes.OfType<AiSearchView>());
        Assert.Single(textNodes.OfType<AiTextSearchChromeView>());
        Assert.Empty(textNodes.OfType<FinderToolbarView>());

        // Navigating back via VM history transitions cleanly from Page "Ai" back to "Files" with tag detail path.
        Assert.True(fl.CanGoBack);
        await fl.NavigateBackAsync();
        await WaitUntilAsync(() => fl.CurrentPath == tagDetailPath && !fl.IsDirectoryLoading);
        await Dispatcher.UIThread.InvokeAsync(() => { });
        Assert.Equal(tagDetailPath, fl.CurrentPath);
        Assert.True(fl.IsAiView);
        Assert.False(fl.IsAiTextSearchPage);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));
    }

    [Fact]
    public async Task OpenAiInActiveOrNewTab_UsesCanonicalTopLevelPath_AndOpensNewTabFromSettings()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform)
            return;

        using var scope = new AiNavigationTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/ai-open-mode";
        var (shell, vm, fl) = scope.CreateShell(dir, MakeFile(dir, "a.jpg"));
        await shell.RestoredFolderTabsTask;

        InvokeNonPublicVoid(shell, "OpenAiInActiveOrNewTab", "faces");
        await WaitUntilAsync(() => fl.CurrentPath == VirtualPath.AiPeople && !fl.IsDirectoryLoading);
        Assert.Single(vm.Tabs);
        Assert.Equal(VirtualPath.AiPeople, fl.CurrentPath);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        InvokeNonPublicVoid(shell, "OpenAiInActiveOrNewTab", "text");
        await WaitUntilAsync(() => fl.CurrentPath == VirtualPath.AiTextSearch && !fl.IsDirectoryLoading);
        Assert.Single(vm.Tabs);
        Assert.Equal(VirtualPath.AiTextSearch, fl.CurrentPath);
        Assert.Equal("Ai", GetNonPublicProperty<string>(shell, "ActivePage"));

        // Opening AI while Settings tab is active creates a new tab without replacing Settings.
        InvokeNonPublicVoid(shell, "NavigateTo", VirtualPath.Settings);
        Assert.Equal(2, vm.Tabs.Count);
        Assert.Equal("Settings", GetNonPublicProperty<string>(shell, "ActivePage"));

        InvokeNonPublicVoid(shell, "OpenAiInActiveOrNewTab", "category");
        Assert.Equal(3, vm.Tabs.Count);
        var aiFl = vm.SelectedTab!.FileList;
        await WaitUntilAsync(() => aiFl.CurrentPath == VirtualPath.AiCategories && !aiFl.IsDirectoryLoading);
        Assert.Equal(VirtualPath.AiCategories, aiFl.CurrentPath);
        Assert.True(aiFl.IsAiView);
        Assert.False(aiFl.IsAiTextSearchPage);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));
    }

    [Fact]
    public async Task OpenPathInNewTab_And_DuplicateTabAt_PreserveExactAiSentinelPath()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform)
            return;

        using var scope = new AiNavigationTestScope();
        scope.TrackAccess(new FeatureAccessService(subscription: null, store: null, enabled: false));

        const string dir = "/virtual/ai-duplicate";
        var (shell, vm, _) = scope.CreateShell(dir, MakeFile(dir, "a.jpg"));
        await shell.RestoredFolderTabsTask;

        // Open face detail path in a new tab -> preserves exact sentinel and renders Files workspace.
        var facePath = $"{VirtualPath.AiFacePrefix}7";
        InvokeNonPublicVoid(shell, "OpenPathInNewTab", facePath);
        Assert.Equal(2, vm.Tabs.Count);
        var faceTabIdx = vm.Tabs.IndexOf(vm.SelectedTab!);
        var faceFl = vm.SelectedTab!.FileList;
        await WaitUntilAsync(() => faceFl.CurrentPath == facePath && !faceFl.IsDirectoryLoading);
        Assert.Equal(facePath, faceFl.CurrentPath);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        // Duplicate face detail tab -> new tab navigates to the exact source CurrentPath.
        InvokeNonPublicVoid(shell, "DuplicateTabAt", faceTabIdx);
        Assert.Equal(3, vm.Tabs.Count);
        var dupFaceFl = vm.SelectedTab!.FileList;
        await WaitUntilAsync(() => dupFaceFl.CurrentPath == facePath && !dupFaceFl.IsDirectoryLoading);
        Assert.Equal(facePath, dupFaceFl.CurrentPath);
        Assert.True(dupFaceFl.IsAiView);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        // Open and duplicate text search tab -> new tab navigates to __ai:textsearch on Page "Ai".
        InvokeNonPublicVoid(shell, "OpenPathInNewTab", VirtualPath.AiTextSearch);
        Assert.Equal(4, vm.Tabs.Count);
        var textTabIdx = vm.Tabs.IndexOf(vm.SelectedTab!);
        var textFl = vm.SelectedTab!.FileList;
        await WaitUntilAsync(() => textFl.CurrentPath == VirtualPath.AiTextSearch && !textFl.IsDirectoryLoading);
        Assert.Equal(VirtualPath.AiTextSearch, textFl.CurrentPath);
        Assert.Equal("Ai", GetNonPublicProperty<string>(shell, "ActivePage"));

        InvokeNonPublicVoid(shell, "DuplicateTabAt", textTabIdx);
        Assert.Equal(5, vm.Tabs.Count);
        var dupTextFl = vm.SelectedTab!.FileList;
        await WaitUntilAsync(() => dupTextFl.CurrentPath == VirtualPath.AiTextSearch && !dupTextFl.IsDirectoryLoading);
        Assert.Equal(VirtualPath.AiTextSearch, dupTextFl.CurrentPath);
        Assert.True(dupTextFl.IsAiTextSearchPage);
        Assert.Equal("Ai", GetNonPublicProperty<string>(shell, "ActivePage"));
    }

    [Fact]
    public async Task AiNavigation_EnforcesFeatureGateForDetailAndTextPaths_WithoutMutatingTabs()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform)
            return;

        using var scope = new AiNavigationTestScope();
        scope.TrackAccess(await CreateFreeAccessAsync());

        const string dir = "/virtual/ai-gate";
        var (shell, vm, fl) = scope.CreateShell(dir, MakeFile(dir, "a.jpg"));
        await shell.RestoredFolderTabsTask;
        App.RecordActiveShellWindow(shell);

        InvokeNonPublicVoid(shell, "NavigateTo", $"{VirtualPath.AiFacePrefix}9");
        Assert.True(shell.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.AiClassification, shell.RequestedSubscriptionFeatureForTests);
        Assert.Equal(dir, fl.CurrentPath);
        Assert.Single(vm.Tabs);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));

        shell.CloseSubscription();
        InvokeNonPublicVoid(shell, "OpenPathInNewTab", $"{VirtualPath.AiPrefix}scene:sunset");
        Assert.True(shell.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.AiClassification, shell.RequestedSubscriptionFeatureForTests);
        Assert.Single(vm.Tabs);

        shell.CloseSubscription();
        InvokeNonPublicVoid(shell, "NavigateTo", VirtualPath.AiTextSearch);
        Assert.True(shell.IsSubscriptionOpenForTests);
        Assert.Equal(PremiumFeature.ContentSearch, shell.RequestedSubscriptionFeatureForTests);
        Assert.Equal(dir, fl.CurrentPath);
        Assert.Equal("Files", GetNonPublicProperty<string>(shell, "ActivePage"));
    }
}
