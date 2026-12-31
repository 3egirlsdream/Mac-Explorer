using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class BatchRenameProductionEntryParityTests
{
    [Fact]
    public async Task ToolbarAndHelper_RequireExplicitLegalSelection_EndFallbackToFirstTwenty()
    {
        using var fixture = new ShellFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var toolbar = new FinderToolbarView(fixture.FileList);
        var opened = new List<BatchRenameRequest>();
        fixture.Shell.OpenBatchRenameOverrideForTests = (owner, request) =>
        {
            Assert.Same(fixture.FileList, owner);
            opened.Add(request);
            return 1;
        };

        // The directory contains 25 entries but none is selected.
        Assert.Equal(25, fixture.FileList.Entries.Count);
        fixture.FileList.ClearSelection();
        Assert.False(toolbar.CanBatchRenameSelection);
        Assert.False(fixture.Shell.OpenSelectedBatchRenameForOwner(fixture.FileList));
        Assert.Empty(opened);

        var chosen = new[] { fixture.FileList.Entries[24], fixture.FileList.Entries[3] };
        fixture.FileList.SetSelection(chosen);
        var expected = fixture.FileList.CreateBatchRenameRequest();
        Assert.True(toolbar.CanBatchRenameSelection);
        Assert.True(fixture.Shell.OpenSelectedBatchRenameForOwner(fixture.FileList));
        var actual = Assert.Single(opened);
        Assert.Equal(expected.Entries.Select(x => x.FullPath), actual.Entries.Select(x => x.FullPath));
        Assert.Equal(2, actual.Entries.Count);

        var virtualEntry = new FileSystemEntry
        {
            Name = "virtual", FullPath = VirtualPath.AiFacePrefix + "1", IsVirtual = true,
            IsDirectory = true, VirtualFolderType = "face", VirtualFolderKey = "1"
        };
        fixture.FileList.SetSelection([chosen[0], virtualEntry]);
        Assert.False(toolbar.CanBatchRenameSelection);
        Assert.False(fixture.Shell.OpenSelectedBatchRenameForOwner(fixture.FileList));
        Assert.Single(opened);
    }

    [Fact]
    public async Task CopilotEvent_ConsumesExactlyRequestedOwnerSnapshot_RulesOptions_AndRejectsStalePane()
    {
        using var fixture = new ShellFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var queue = new Queue<Action>();
        fixture.Shell.BatchAndTaskDispatchOverrideForTests = queue.Enqueue;
        var opened = new List<(FileListViewModel Owner, BatchRenameRequest Request)>();
        fixture.Shell.OpenBatchRenameOverrideForTests = (owner, request) =>
        {
            opened.Add((owner, request));
            return 1;
        };
        var a = fixture.FileList.Entries[0];
        var b = fixture.FileList.Entries[2];
        var rule = new BatchRenameRule { Type = BatchRenameRuleType.Template, TemplateText = "sample_{n:000}" };
        var request = new BatchRenameRequest
        {
            Entries = [a],
            Rules = [rule],
            Options = new BatchRenameOptions { Descending = true, RestartPerDirectory = true },
            ExcludedPaths = new HashSet<string>(StringComparer.Ordinal) { a.FullPath },
            ManualNames = new Dictionary<string, string> { [a.FullPath] = "custom.txt" }
        };

        // Copilot supplies a captured snapshot. Current selection can differ, even be empty.
        fixture.FileList.ClearSelection();
        fixture.FileList.RaiseRequestBatchRename(request);
        Assert.Null(fixture.FileList.PendingBatchRenameRequest);
        Assert.Single(queue);
        fixture.FileList.SetSelection([b]);
        rule.TemplateText = "changed_after_event";
        queue.Dequeue()();

        var got = Assert.Single(opened);
        Assert.Same(fixture.FileList, got.Owner);
        Assert.Equal(a.FullPath, Assert.Single(got.Request.Entries).FullPath);
        Assert.Equal("sample_{n:000}", Assert.Single(got.Request.Rules).TemplateText);
        Assert.True(got.Request.Options.Descending);
        Assert.True(got.Request.Options.RestartPerDirectory);
        Assert.Contains(a.FullPath, got.Request.ExcludedPaths);
        Assert.Equal("custom.txt", got.Request.ManualNames[a.FullPath]);

        // A queued event from the old owning pane must not retarget to a newly active pane.
        fixture.FileList.RaiseRequestBatchRename(request);
        Assert.Single(queue);
        using var other = fixture.CreateFileList();
        fixture.ViewModel.AddTab(other, select: true);
        queue.Dequeue()();
        Assert.Single(opened);
        Assert.Null(fixture.FileList.PendingBatchRenameRequest);
    }

    [Fact]
    public async Task TaskPanelEvent_OpensIdempotently_AndStaleOwnerDoesNotOpen()
    {
        using var fixture = new ShellFixture();
        await fixture.Shell.RestoredFolderTabsTask;
        var queue = new Queue<Action>();
        fixture.Shell.BatchAndTaskDispatchOverrideForTests = queue.Enqueue;
        Assert.False(fixture.Shell.IsOwnerTaskPanelOpenForTests);

        fixture.FileList.RaiseRequestShowTaskPanel();
        fixture.FileList.RaiseRequestShowTaskPanel();
        Assert.Equal(2, queue.Count);
        queue.Dequeue()();
        Assert.True(fixture.Shell.IsOwnerTaskPanelOpenForTests);
        queue.Dequeue()();
        Assert.True(fixture.Shell.IsOwnerTaskPanelOpenForTests);

        // A new independent shell starts closed; the old queued owner cannot open it after switch.
        using var stale = new ShellFixture(resetGlobalSession: false);
        await stale.Shell.RestoredFolderTabsTask;
        stale.Shell.BatchAndTaskDispatchOverrideForTests = queue.Enqueue;
        stale.FileList.RaiseRequestShowTaskPanel();
        using var other = stale.CreateFileList();
        stale.ViewModel.AddTab(other, select: true);
        queue.Dequeue()();
        Assert.False(stale.Shell.IsOwnerTaskPanelOpenForTests);
    }

    private sealed class ShellFixture : IDisposable
    {
        private readonly FeatureAccessService? _oldFeatureAccess;
        private readonly bool _oldShuttingDown;
        private readonly FeatureAccessService _allowed;
        private readonly ServiceProvider _services;
        private readonly FakeFiles _files;
        private readonly bool _resetGlobalSession;
        public MainShellView Shell { get; }
        public MainWindowViewModel ViewModel { get; }
        public FileListViewModel FileList { get; }

        public ShellFixture(bool resetGlobalSession = true)
        {
            _resetGlobalSession = resetGlobalSession;
            _oldFeatureAccess = FeatureAccess.Current;
            _oldShuttingDown = App.IsShuttingDown;
            App.IsShuttingDown = false;
            if (resetGlobalSession) App.ResetSessionStateForTests();
            _allowed = new FeatureAccessService(subscription: null, store: null, enabled: false);
            FeatureAccess.Current = _allowed;
            _files = new FakeFiles();
            FileList = CreateFileList();
            _services = new ServiceCollection()
                .AddSingleton<IBackgroundTaskManager>(new InertTaskManager())
                .AddTransient(_ => CreateFileList())
                .BuildServiceProvider();
            ViewModel = new MainWindowViewModel(FileList);
            Shell = new MainShellView(ViewModel, _services, captureDir: null, verifyInteractions: false,
                realTestIpcDir: null, initialPath: _files.Work, initialReveal: false,
                allowSessionRestore: false, explicitSession: null);
        }

        public FileListViewModel CreateFileList()
            => new(new NavigationViewModel(_files), new FileOpsViewModel(fileService: _files),
                new SearchViewModel(), new ArchiveViewModel(), new AiViewModel(isAnalysisSupported: false),
                new PinnedFoldersViewModel(), new SortFilterViewModel(), _files);

        public void Dispose()
        {
            Shell.DisposeSessionForTests();
            _services.Dispose();
            FileList.Dispose();
            _files.Dispose();
            _allowed.Dispose();
            FeatureAccess.Current = _oldFeatureAccess;
            App.IsShuttingDown = _oldShuttingDown;
            if (_resetGlobalSession) App.ResetSessionStateForTests();
        }
    }

    private sealed class FakeFiles : IFileService, IDisposable
    {
        private readonly FileSystemEntry[] _entries;
        public string Work { get; } = Path.Combine(Path.GetTempPath(), $"fkfinder-batch-rename-{Guid.NewGuid():N}");
        public FakeFiles()
        {
            Directory.CreateDirectory(Work);
            _entries = Enumerable.Range(1, 25).Select(i =>
            {
                var name = $"sample-{i:D2}.txt";
                return new FileSystemEntry { FullPath = Path.Combine(Work, name), Name = name, Extension = ".txt", Size = i };
            }).ToArray();
        }
        public void Dispose()
        {
            try { Directory.Delete(Work, recursive: true); } catch { }
        }
        public string HomeDirectory => Work;
        public string RootDirectory => Path.GetPathRoot(Work)!;
        public string TrashDirectory => Path.Combine(Work, "fake-trash");
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>(path == Work ? _entries : []);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(string path,
            int batchSize = 256, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (path == Work) yield return _entries;
            await Task.CompletedTask;
        }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult(_entries.FirstOrDefault(e => e.FullPath == path));
        public Task<bool> ExistsAsync(string path) => Task.FromResult(path == Work || _entries.Any(e => e.FullPath == path));
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw Forbidden();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw Forbidden();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw Forbidden();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw Forbidden();
        public Task RenameAsync(string path, string newName) => throw Forbidden();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw Forbidden();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw Forbidden();
        public Task DeletePermanentlyAsync(string path) => throw Forbidden();
        public Task EmptyTrashAsync() => throw Forbidden();
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw Forbidden();
        private static InvalidOperationException Forbidden() => new("Test must not perform real file operations");
    }

    private sealed class InertTaskManager : IBackgroundTaskManager
    {
        public IReadOnlyList<BackgroundTaskInfo> Tasks => [];
        public event Action? TasksChanged;
        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null) => throw new InvalidOperationException("No tasks may execute");
        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null) => throw new InvalidOperationException("No tasks may execute");
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) => throw new InvalidOperationException("No tasks may execute");
        public void CompleteTask(string taskId) => throw new InvalidOperationException("No tasks may execute");
        public void FailTask(string taskId, string error, string? errorDetail = null) => throw new InvalidOperationException("No tasks may execute");
        public void CancelTask(string taskId) => throw new InvalidOperationException("No tasks may execute");
        public void RetryTask(string taskId) => throw new InvalidOperationException("No tasks may execute");
        public void MinimizeTask(string taskId) => throw new InvalidOperationException("No tasks may execute");
        public void RemoveTask(string taskId) => throw new InvalidOperationException("No tasks may execute");
    }
}
