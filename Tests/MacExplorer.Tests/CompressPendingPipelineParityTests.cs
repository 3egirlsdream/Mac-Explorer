using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class CompressPendingPipelineParityTests
{
    [Fact]
    public async Task ContextMenuCompress_RoutesThroughPendingPipeline_PreservesCapturedSelectionFormatAndTag()
    {
        AwModalHost.CloseAll();
        var tag = new FileTag("Work", FileTagCatalog.CustomTagColor, FileTagKind.Custom);
        var settings = new FakeSettingsService();
        settings.Set(ArchivePreferences.DefaultFormat, ArchiveFormat.TarGz.ToString());

        using var harness = CreateHarness(settings: settings);
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = tag.VirtualPath;

        var entryA = MakeFile("/virtual/work/alpha.txt");
        var entryB = MakeFile("/virtual/work/beta.txt");
        var unrelated = MakeFile("/virtual/work/other.txt");
        harness.FileList.SelectedEntries.Add(entryA);
        harness.FileList.SelectedEntries.Add(entryB);

        var ctx = new ContextMenuContext
        {
            FileList = harness.FileList,
            Services = harness.Services,
            SelectedEntries = [entryA, entryB],
            TargetEntry = entryA
        };
        var menuItems = AwContextMenuBuilder.BuildFileMenu(ctx);
        var compressItem = Assert.Single(menuItems, item => item.Label == LocalizationText.Get("压缩"));
        Assert.False(compressItem.IsDisabled);

        // Mutate live selection after building the menu: click must still use captured entries.
        harness.FileList.SelectedEntries.Clear();
        harness.FileList.SelectedEntries.Add(unrelated);

        compressItem.OnClick();

        Assert.Empty(harness.ArchiveService.CompressCalls);
        Assert.True(harness.FileList.IsCompressDialogVisible);
        var pending = Assert.IsType<CompressOptions>(harness.FileList.PendingCompressOptions);
        Assert.Equal(ArchiveFormat.TarGz, pending.Format);
        Assert.Equal(tag, pending.Tag);
        Assert.Equal(new[] { entryA.FullPath, entryB.FullPath }, pending.SourcePaths);

        var topModal = AwModalHost.GetTopEntry();
        Assert.NotNull(topModal);
        Assert.NotNull(topModal!.OnEnterConfirm);

        var taskDone = harness.TaskManager.ExpectNextCompletion();
        topModal.OnEnterConfirm!();

        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));
        var completedRequest = await taskDone.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.FileList.IsCompressDialogVisible);
        Assert.Null(harness.FileList.PendingCompressOptions);
        Assert.Equal(BackgroundTaskKind.Compress, completedRequest.Kind);
        Assert.Equal(harness.FileList.TaskOriginId, completedRequest.OriginId);

        var compressCall = Assert.Single(harness.ArchiveService.CompressCalls);
        Assert.Equal(ArchiveFormat.TarGz, compressCall.Format);
        Assert.Equal(new[] { entryA.FullPath, entryB.FullPath }, compressCall.SourcePaths);
        Assert.Equal(tag, compressCall.Tag);

        var tagged = Assert.Single(harness.TagService.TaggedOutputs);
        Assert.Equal(tag, tagged.Tag);
        Assert.Equal(Path.Combine(compressCall.OutputDirectory, compressCall.OutputFileName), tagged.Path);
        Assert.Contains(compressCall.OutputDirectory, harness.DirectoryNotifier.NotifiedDirectories);
    }

    [Fact]
    public async Task ContextMenuAndVmGuards_BlockStalePathBrowseOnlyCloudAndNormalizeTreeSelection()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/dirA";

        var fileA = MakeFile("/virtual/dirA/report.txt");
        var ctx = new ContextMenuContext
        {
            FileList = harness.FileList,
            Services = harness.Services,
            SelectedEntries = [fileA],
            TargetEntry = fileA
        };
        var menuItems = AwContextMenuBuilder.BuildFileMenu(ctx);
        var compressItem = Assert.Single(menuItems, item => item.Label == LocalizationText.Get("压缩"));

        // Stale path guard: navigating away before clicking must not queue a compress dialog.
        harness.Navigation.CurrentPath = "/virtual/dirB";
        compressItem.OnClick();
        Assert.False(harness.FileList.IsCompressDialogVisible);
        Assert.Null(harness.FileList.PendingCompressOptions);
        Assert.Empty(harness.ArchiveService.CompressCalls);

        // Cloud guard: cloud-blocked entry disables context item and fails RequestCompressForEntries.
        var cloudFile = MakeFile("/virtual/dirB/cloud.txt");
        cloudFile.IsCloudOnly = true;
        harness.FileList.SetCloudDriveServiceForTests(new FakeCloudDriveService(blockCompressPath: cloudFile.FullPath));
        var cloudMenu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
        {
            FileList = harness.FileList,
            Services = harness.Services,
            SelectedEntries = [cloudFile],
            TargetEntry = cloudFile
        });
        var cloudItem = Assert.Single(cloudMenu, item => item.Label == LocalizationText.Get("压缩"));
        Assert.True(cloudItem.IsDisabled);
        Assert.False(harness.FileList.RequestCompressForEntries([cloudFile], expectedCurrentPath: "/virtual/dirB"));
        Assert.False(harness.FileList.IsCompressDialogVisible);

        // Browse-only guard.
        var browseOnly = CreateFileList(
            harness.FileService,
            harness.ArchiveService,
            harness.TaskManager,
            harness.Settings,
            harness.TagService,
            harness.DirectoryNotifier,
            isBrowseOnly: true);
        try
        {
            browseOnly.Navigation.CurrentPath = "/virtual/dirB";
            var localFile = MakeFile("/virtual/dirB/item.txt");
            var browseMenu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = browseOnly.FileList,
                Services = harness.Services,
                SelectedEntries = [localFile],
                TargetEntry = localFile
            });
            var browseItem = Assert.Single(browseMenu, item => item.Label == LocalizationText.Get("压缩"));
            Assert.True(browseItem.IsDisabled);
            Assert.False(browseOnly.FileList.RequestCompressForEntries([localFile], expectedCurrentPath: "/virtual/dirB"));
        }
        finally
        {
            browseOnly.FileList.Dispose();
        }

        // Tree selection normalization drops descendants of selected folders.
        harness.FileList.SetCloudDriveServiceForTests(NoOpCloudDriveService.Instance);
        harness.FileList.SetViewMode(ViewMode.Tree);

        var parentFolder = MakeDirectory("/virtual/dirB/folder");
        var childFile = MakeFile("/virtual/dirB/folder/nested.txt");
        var gate = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CompressOptions? observed = null;
        harness.Shell.ShowCompressDialogOverrideForTests = (opts, _) =>
        {
            observed = opts;
            return gate.Task;
        };
        Assert.True(harness.FileList.RequestCompressForEntries([parentFolder, childFile], expectedCurrentPath: "/virtual/dirB"));
        Assert.NotNull(observed);
        Assert.Equal(new[] { parentFolder.FullPath }, observed!.SourcePaths);
        gate.TrySetResult(null);
        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ShowCompressDialog_RoutesThroughActualPropertyRoute_AndCancelClearsPending()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/docs";

        var doc = MakeFile("/virtual/docs/notes.md");
        harness.FileList.SelectedEntries.Add(doc);
        harness.FileList.ShowCompressDialog();

        Assert.True(harness.FileList.IsCompressDialogVisible);
        Assert.NotNull(AwModalHost.GetTopEntry());

        AwModalHost.DismissTop();
        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(harness.FileList.IsCompressDialogVisible);
        Assert.Null(harness.FileList.PendingCompressOptions);
        Assert.Empty(harness.ArchiveService.CompressCalls);
    }

    [Fact]
    public async Task MainShell_QueuesDistinctVisiblePaneRequests_StrictlyOneModalAtATime()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/pane1";

        var second = CreateFileList(
            harness.FileService,
            harness.ArchiveService,
            harness.TaskManager,
            harness.Settings,
            harness.TagService,
            harness.DirectoryNotifier);
        try
        {
            second.Navigation.CurrentPath = "/virtual/pane2";
            var secondTab = harness.MainVm.AddTab(second.FileList, select: false);
            harness.MainVm.VisiblePanes.Add(secondTab);
            harness.Shell.SyncVisiblePaneTrackingForTests();

            var gates = new List<TaskCompletionSource<CompressOptions?>>();
            var shown = new List<CompressOptions>();
            var activeCount = 0;
            var maxConcurrent = 0;

            harness.Shell.ShowCompressDialogOverrideForTests = async (opts, ct) =>
            {
                var current = Interlocked.Increment(ref activeCount);
                maxConcurrent = Math.Max(maxConcurrent, current);
                shown.Add(opts);
                var tcs = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
                gates.Add(tcs);
                using var reg = ct.Register(() => tcs.TrySetResult(null));
                try { return await tcs.Task.ConfigureAwait(false); }
                finally { Interlocked.Decrement(ref activeCount); }
            };

            var file1 = MakeFile("/virtual/pane1/one.txt");
            var file2 = MakeFile("/virtual/pane2/two.txt");
            Assert.True(harness.FileList.RequestCompressForEntries([file1], expectedCurrentPath: "/virtual/pane1"));
            Assert.True(second.FileList.RequestCompressForEntries([file2], expectedCurrentPath: "/virtual/pane2"));

            Assert.Equal(1, maxConcurrent);
            Assert.Single(shown);
            Assert.Equal(new[] { file1.FullPath }, shown[0].SourcePaths);
            Assert.Equal(1, harness.Shell.QueuedCompressCountForTests);

            var firstTaskDone = harness.TaskManager.ExpectNextCompletion();
            gates[0].TrySetResult(shown[0]);
            await firstTaskDone.WaitAsync(TimeSpan.FromSeconds(5));

            // Wait briefly for the loop to present the queued second pane dialog.
            await WaitUntilAsync(() => shown.Count == 2);
            Assert.Equal(1, maxConcurrent);
            Assert.Equal(new[] { file2.FullPath }, shown[1].SourcePaths);

            var secondTaskDone = harness.TaskManager.ExpectNextCompletion();
            gates[1].TrySetResult(shown[1]);
            await secondTaskDone.WaitAsync(TimeSpan.FromSeconds(5));
            await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, harness.ArchiveService.CompressCalls.Count);
            Assert.Equal(new[] { file1.FullPath }, harness.ArchiveService.CompressCalls[0].SourcePaths);
            Assert.Equal(new[] { file2.FullPath }, harness.ArchiveService.CompressCalls[1].SourcePaths);
        }
        finally
        {
            second.FileList.Dispose();
        }
    }

    [Fact]
    public async Task MainShell_CancelsActiveCompressOnNavigation_AndPreventsStaleConfirm()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/dirA";

        var gate = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedCt = default;
        CompressOptions? observedOptions = null;

        harness.Shell.ShowCompressDialogOverrideForTests = (opts, ct) =>
        {
            observedOptions = opts;
            observedCt = ct;
            return gate.Task;
        };

        var fileA = MakeFile("/virtual/dirA/a.txt");
        Assert.True(harness.FileList.RequestCompressForEntries([fileA], expectedCurrentPath: "/virtual/dirA"));
        Assert.NotNull(observedOptions);
        Assert.False(observedCt.IsCancellationRequested);

        // Navigate away while dialog is open.
        harness.Navigation.CurrentPath = "/virtual/dirB";
        Assert.True(observedCt.IsCancellationRequested);
        Assert.False(harness.FileList.IsCompressDialogVisible);

        // Even if a racy dialog result arrives afterwards, ConfirmCompress must NOT fire.
        gate.TrySetResult(observedOptions);
        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(harness.ArchiveService.CompressCalls);
        Assert.False(harness.FileList.IsCompressDialogVisible);
    }

    [Fact]
    public async Task MainShell_NewRequestOnSameOwner_CancelsOldWithoutClobberingNewRequest()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/same";

        var gates = new List<TaskCompletionSource<CompressOptions?>>();
        var tokens = new List<CancellationToken>();
        var shown = new List<CompressOptions>();

        harness.Shell.ShowCompressDialogOverrideForTests = (opts, ct) =>
        {
            shown.Add(opts);
            tokens.Add(ct);
            var tcs = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
            gates.Add(tcs);
            ct.Register(() => tcs.TrySetResult(null));
            return tcs.Task;
        };

        var firstFile = MakeFile("/virtual/same/first.txt");
        var secondFile = MakeFile("/virtual/same/second.txt");

        Assert.True(harness.FileList.RequestCompressForEntries([firstFile], expectedCurrentPath: "/virtual/same"));
        Assert.Single(shown);

        // Trigger a new compress request on the same owner while the first dialog is still open.
        Assert.True(harness.FileList.RequestCompressForEntries([secondFile], expectedCurrentPath: "/virtual/same"));
        Assert.True(tokens[0].IsCancellationRequested);

        await WaitUntilAsync(() => shown.Count == 2);
        Assert.True(harness.FileList.IsCompressDialogVisible);
        Assert.Equal(new[] { secondFile.FullPath }, shown[1].SourcePaths);

        var taskDone = harness.TaskManager.ExpectNextCompletion();
        gates[1].TrySetResult(shown[1]);
        await taskDone.WaitAsync(TimeSpan.FromSeconds(5));
        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

        var call = Assert.Single(harness.ArchiveService.CompressCalls);
        Assert.Equal(new[] { secondFile.FullPath }, call.SourcePaths);
    }

    [Fact]
    public async Task MainShell_CancelsPendingCompress_OnUnmountAndWindowClose()
    {
        AwModalHost.CloseAll();
        using var harness = CreateHarness();
        await harness.Shell.RestoredFolderTabsTask;
        harness.Navigation.CurrentPath = "/virtual/close";

        var gate = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedCt = default;
        harness.Shell.ShowCompressDialogOverrideForTests = (_, ct) =>
        {
            observedCt = ct;
            ct.Register(() => gate.TrySetResult(null));
            return gate.Task;
        };

        var file = MakeFile("/virtual/close/sample.txt");
        Assert.True(harness.FileList.RequestCompressForEntries([file], expectedCurrentPath: "/virtual/close"));
        Assert.False(observedCt.IsCancellationRequested);

        harness.Shell.TriggerUnmountForTests();
        await harness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(observedCt.IsCancellationRequested);
        Assert.False(harness.FileList.IsCompressDialogVisible);
        Assert.Null(harness.FileList.PendingCompressOptions);
        Assert.Empty(harness.ArchiveService.CompressCalls);

        // Also verify window close cancels active compress dialog cleanly.
        using var closeHarness = CreateHarness();
        await closeHarness.Shell.RestoredFolderTabsTask;
        closeHarness.Navigation.CurrentPath = "/virtual/window-close";

        var closeGate = new TaskCompletionSource<CompressOptions?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken closeCt = default;
        closeHarness.Shell.ShowCompressDialogOverrideForTests = (_, ct) =>
        {
            closeCt = ct;
            ct.Register(() => closeGate.TrySetResult(null));
            return closeGate.Task;
        };

        var closeFile = MakeFile("/virtual/window-close/item.txt");
        Assert.True(closeHarness.FileList.RequestCompressForEntries([closeFile], expectedCurrentPath: "/virtual/window-close"));
        Assert.False(closeCt.IsCancellationRequested);

        closeHarness.Shell.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false);
        await closeHarness.Shell.PendingCompressLoopTaskForTests.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(closeCt.IsCancellationRequested);
        Assert.False(closeHarness.FileList.IsCompressDialogVisible);
        Assert.Null(closeHarness.FileList.PendingCompressOptions);
        Assert.Empty(closeHarness.ArchiveService.CompressCalls);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException("Timed out waiting for expected compress pipeline state.");
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static FileSystemEntry MakeFile(string fullPath) => new()
    {
        FullPath = fullPath,
        Name = Path.GetFileName(fullPath),
        Extension = Path.GetExtension(fullPath),
        IsDirectory = false,
        IsReadable = true,
        IsWritable = true
    };

    private static FileSystemEntry MakeDirectory(string fullPath) => new()
    {
        FullPath = fullPath,
        Name = Path.GetFileName(fullPath),
        IsDirectory = true,
        IsReadable = true,
        IsWritable = true
    };

    private static TestHarness CreateHarness(FakeSettingsService? settings = null)
    {
        var fileService = new FakeFileService();
        var archiveService = new FakeArchiveService();
        var taskManager = new FakeBackgroundTaskManager();
        var settingsService = settings ?? new FakeSettingsService();
        var tagService = new FakeFileTagService();
        var notifier = new FakeDirectoryChangeNotifier();

        var flBundle = CreateFileList(
            fileService,
            archiveService,
            taskManager,
            settingsService,
            tagService,
            notifier);

        var mainVm = new MainWindowViewModel(flBundle.FileList);
        var sc = new ServiceCollection();
        sc.AddSingleton<IFileService>(fileService);
        sc.AddSingleton<IArchiveService>(archiveService);
        sc.AddSingleton<IBackgroundTaskManager>(taskManager);
        sc.AddSingleton<ISettingsService>(settingsService);
        sc.AddSingleton<IFileTagService>(tagService);
        sc.AddSingleton<IDirectoryChangeNotifier>(notifier);
        var sp = sc.BuildServiceProvider();

        var shell = new MainShellView(
            mainVm,
            sp,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: VirtualPath.Home,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null)
        {
            CompressUiPostOverrideForTests = action => action()
        };

        return new TestHarness(
            shell,
            mainVm,
            flBundle.FileList,
            flBundle.Navigation,
            fileService,
            archiveService,
            taskManager,
            settingsService,
            tagService,
            notifier,
            sp);
    }

    private static (FileListViewModel FileList, NavigationViewModel Navigation) CreateFileList(
        IFileService fileService,
        IArchiveService archiveService,
        IBackgroundTaskManager taskManager,
        ISettingsService settingsService,
        IFileTagService tagService,
        IDirectoryChangeNotifier notifier,
        bool isBrowseOnly = false)
    {
        var navigation = new NavigationViewModel(fileService);
        var fileOps = new FileOpsViewModel(
            fileService: fileService,
            taskManager: taskManager,
            directoryChangeNotifier: notifier,
            fileTagService: tagService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel(archiveService, taskManager);
        var ai = new AiViewModel(isAnalysisSupported: false);
        var pinned = new PinnedFoldersViewModel(settingsService: settingsService);
        var sortFilter = new SortFilterViewModel(settingsService);
        var fileList = new FileListViewModel(
            navigation,
            fileOps,
            search,
            archive,
            ai,
            pinned,
            sortFilter,
            fileService,
            settingsService: settingsService,
            archiveService: archiveService,
            directoryChangeNotifier: notifier,
            fileTagService: tagService)
        {
            IsBrowseOnly = isBrowseOnly
        };
        return (fileList, navigation);
    }

    private sealed class TestHarness(
        MainShellView shell,
        MainWindowViewModel mainVm,
        FileListViewModel fileList,
        NavigationViewModel navigation,
        FakeFileService fileService,
        FakeArchiveService archiveService,
        FakeBackgroundTaskManager taskManager,
        FakeSettingsService settings,
        FakeFileTagService tagService,
        FakeDirectoryChangeNotifier directoryNotifier,
        ServiceProvider services) : IDisposable
    {
        public MainShellView Shell { get; } = shell;
        public MainWindowViewModel MainVm { get; } = mainVm;
        public FileListViewModel FileList { get; } = fileList;
        public NavigationViewModel Navigation { get; } = navigation;
        public FakeFileService FileService { get; } = fileService;
        public FakeArchiveService ArchiveService { get; } = archiveService;
        public FakeBackgroundTaskManager TaskManager { get; } = taskManager;
        public FakeSettingsService Settings { get; } = settings;
        public FakeFileTagService TagService { get; } = tagService;
        public FakeDirectoryChangeNotifier DirectoryNotifier { get; } = directoryNotifier;
        public ServiceProvider Services { get; } = services;

        public void Dispose()
        {
            Shell.DisposeSessionForTests();
            AwModalHost.CloseAll();
            FileList.Dispose();
            Services.Dispose();
        }
    }

    private sealed class FakeFileService : IFileService
    {
        public string HomeDirectory => "/virtual/home";
        public string RootDirectory => "/";
        public string TrashDirectory => "/virtual/trash";
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? "/";
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => ["/"];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeArchiveService : IArchiveService
    {
        public List<CompressOptions> CompressCalls { get; } = [];
        public bool IsArchiveFile(string filePath) => false;
        public Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(string archivePath, string internalPath = "", string? password = null)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public Task ExtractAsync(string archivePath, string destinationPath, IProgress<ArchiveProgress>? progress = null,
            CancellationToken ct = default, string? password = null) => Task.CompletedTask;
        public Task<string> ExtractEntryToTempAsync(string archivePath, string entryKey, string? password = null)
            => Task.FromResult(string.Empty);
        public bool IsEncrypted(string archivePath) => false;
        public Task<string> CompressAsync(CompressOptions options, IProgress<ArchiveProgress>? progress = null, CancellationToken ct = default)
        {
            CompressCalls.Add(options);
            return Task.FromResult(Path.Combine(options.OutputDirectory, options.OutputFileName));
        }
    }

    private sealed class FakeBackgroundTaskManager : IBackgroundTaskManager
    {
        private readonly object _gate = new();
        private TaskCompletionSource<FileTaskRequest>? _nextCompletion;

        public List<FileTaskRequest> Requests { get; } = [];
        public IReadOnlyList<BackgroundTaskInfo> Tasks => [];
        public event Action? TasksChanged;

        public Task<FileTaskRequest> ExpectNextCompletion()
        {
            lock (_gate)
            {
                _nextCompletion = new TaskCompletionSource<FileTaskRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _nextCompletion.Task;
            }
        }

        public async Task<T> RunAsync<T>(FileTaskRequest request, Func<FileTaskContext, Task<T>> execute, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            try
            {
                return await FileTaskContext.RunUnmanagedAsync(execute, cancellationToken);
            }
            finally
            {
                TaskCompletionSource<FileTaskRequest>? completion;
                lock (_gate) completion = _nextCompletion;
                completion?.TrySetResult(request);
                TasksChanged?.Invoke();
            }
        }

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null) => new() { Label = label };
        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
            => new() { Label = label, Kind = kind };
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId) { }
        public void FailTask(string taskId, string error, string? errorDetail = null) { }
        public void CancelTask(string taskId) { }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) { }
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, out var i)) return (T)(object)i;
            if (typeof(T).IsEnum && Enum.TryParse(typeof(T), raw, ignoreCase: true, out var e)) return (T)e;
            return defaultValue;
        }
        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? string.Empty);
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class FakeFileTagService : IFileTagService
    {
        public List<(string Path, FileTag Tag)> TaggedOutputs { get; } = [];
        public event EventHandler? TagsChanged;
        public event EventHandler<TagRenamedEventArgs>? TagRenamed;
        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult(new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom));
        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default)
            => Task.FromResult(new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom, ParentName: parentName));
        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default)
        {
            TagRenamed?.Invoke(this, new TagRenamedEventArgs(tag.Name, newName));
            return Task.CompletedTask;
        }
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default)
        {
            if (applied)
            {
                foreach (var path in filePaths)
                    TaggedOutputs.Add((path, tag));
            }
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        }
        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(0, 0));
        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeDirectoryChangeNotifier : IDirectoryChangeNotifier
    {
        public List<string> NotifiedDirectories { get; } = [];
        public void NotifyChanged(string[] directoryPaths, FileListViewModel? excludeVm = null)
            => NotifiedDirectories.AddRange(directoryPaths);
        public void SuppressRefresh(string[] directoryPaths, TimeSpan duration) { }
        public void Subscribe(FileListViewModel vm) { }
        public void Unsubscribe(FileListViewModel vm) { }
    }

    private sealed class FakeCloudDriveService(string blockCompressPath) : ICloudDriveService
    {
        public bool IsSupported => true;
        public string? ICloudDrivePath => "/virtual/icloud";
        public event Action<string, CloudItemState>? ItemStateChanged;
        public bool IsInICloudDrive(string path) => string.Equals(path, blockCompressPath, StringComparison.Ordinal);
        public bool IsCloudOnly(string path) => string.Equals(path, blockCompressPath, StringComparison.Ordinal);
        public bool IsDownloading(string path) => false;
        public bool ShouldBlockAction(FileSystemEntry entry, CloudFileAction action)
            => action == CloudFileAction.Compress && string.Equals(entry.FullPath, blockCompressPath, StringComparison.Ordinal);
        public Task<bool> EnsureDownloadedAsync(string path, Func<Task>? onReady = null, CancellationToken ct = default)
            => Task.FromResult(false);
        public Task EvictAsync(string path, CancellationToken ct = default)
        {
            ItemStateChanged?.Invoke(path, CloudItemState.CloudOnly);
            return Task.CompletedTask;
        }
    }
}
