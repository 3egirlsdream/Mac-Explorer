using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Cloud")]
public sealed class CloudDriveServiceTests : FileListViewModelTestBase, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cloud-drive-tests-").FullName;

    private sealed class FakeBackend : MacCloudDriveService.IBackend
    {
        public string? ICloudDrivePath { get; set; }
        public Dictionary<string, bool> Dataless { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (int State, string? Error)> States { get; } = new(StringComparer.Ordinal);
        public int StartCalls;
        public int EvictCalls;
        public string? StartError { get; set; }
        public string? EvictError { get; set; }

        public bool IsDataless(string path) => Dataless.TryGetValue(path, out var value) && value;
        public string? StartDownload(string path)
        {
            Interlocked.Increment(ref StartCalls);
            return StartError;
        }
        public string? Evict(string path)
        {
            Interlocked.Increment(ref EvictCalls);
            if (EvictError == null) Dataless[path] = true;
            return EvictError;
        }
        public (int State, string? Error) GetDownloadState(string path)
            => States.TryGetValue(path, out var state) ? state : (IsDataless(path) ? 1 : 0, null);
        public void EnsureAccess(string path) { }
    }

    private sealed class FakeTaskManager : IBackgroundTaskManager
    {
        private readonly List<BackgroundTaskInfo> _tasks = [];
        public IReadOnlyList<BackgroundTaskInfo> Tasks => _tasks.ToArray();
        public event Action? TasksChanged;

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
            => AddTask(label, BackgroundTaskKind.Generic, onCompleted);

        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
        {
            var info = new BackgroundTaskInfo { Label = label, Kind = kind, State = BackgroundTaskState.Running, OnCompleted = onCompleted, RetryAction = retryAction };
            _tasks.Add(info);
            TasksChanged?.Invoke();
            return info;
        }

        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t) t.State = BackgroundTaskState.Completed;
            TasksChanged?.Invoke();
        }
        public void FailTask(string taskId, string error, string? errorDetail = null)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t) { t.State = BackgroundTaskState.Failed; t.ErrorMessage = error; }
            TasksChanged?.Invoke();
        }
        public void CancelTask(string taskId)
        {
            if (_tasks.FirstOrDefault(t => t.Id == taskId) is { } t) { t.State = BackgroundTaskState.Cancelled; t.Cts.Cancel(); }
            TasksChanged?.Invoke();
        }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) => _tasks.RemoveAll(t => t.Id == taskId);
    }

    [Fact]
    public void OptionBPolicyBlocksReadActionsAndAllActionsWhileDownloading()
    {
        var filePath = Path.Combine(_root, "doc.pdf");
        var backend = new FakeBackend { ICloudDrivePath = _root };
        backend.Dataless[filePath] = true;
        using var service = new MacCloudDriveService(backend, dispatchToUi: a => a());

        var staticCloud = new FileSystemEntry { FullPath = filePath, Name = "doc.pdf", IsCloudOnly = true };
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.Open));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.OpenWith));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.ArchiveBrowse));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.QuickLook));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.Preview));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.Edit));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.Compress));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.Copy));
        Assert.True(service.ShouldBlockAction(staticCloud, CloudFileAction.CrossVolumeMove));
        Assert.False(service.ShouldBlockAction(staticCloud, CloudFileAction.Delete));
        Assert.False(service.ShouldBlockAction(staticCloud, CloudFileAction.CutMark));
        Assert.False(service.ShouldBlockAction(staticCloud, CloudFileAction.SameVolumeMove));
        Assert.False(service.ShouldBlockAction(staticCloud, CloudFileAction.Rename));

        var downloading = new FileSystemEntry { FullPath = filePath, Name = "doc.pdf", IsCloudOnly = true, IsCloudDownloading = true };
        foreach (var action in Enum.GetValues<CloudFileAction>())
            Assert.True(service.ShouldBlockAction(downloading, action));

        var folder = new FileSystemEntry { FullPath = _root, Name = "Folder", IsDirectory = true, IsCloudOnly = true };
        foreach (var action in Enum.GetValues<CloudFileAction>())
            Assert.False(service.ShouldBlockAction(folder, action));
    }

    [Fact]
    public async Task EnsureDownloadedDeduplicatesAndInvokesReadyAfterMaterialization()
    {
        var filePath = Path.Combine(_root, "video.mov");
        var backend = new FakeBackend { ICloudDrivePath = _root };
        backend.Dataless[filePath] = true;
        backend.States[filePath] = (2, null);
        var tasks = new FakeTaskManager();
        var states = new List<CloudItemState>();
        using var service = new MacCloudDriveService(backend, tasks, dispatchToUi: a => a(), pollDelaysMs: [15]);
        service.ItemStateChanged += (_, s) => states.Add(s);

        var readyCalls = 0;
        var first = service.EnsureDownloadedAsync(filePath, () => { Interlocked.Increment(ref readyCalls); return Task.CompletedTask; });
        var second = service.EnsureDownloadedAsync(filePath, () => { Interlocked.Increment(ref readyCalls); return Task.CompletedTask; });

        Assert.Single(tasks.Tasks);
        Assert.Equal(BackgroundTaskKind.CloudDownload, tasks.Tasks[0].Kind);
        Assert.True(tasks.Tasks[0].IsIndeterminate);

        backend.Dataless[filePath] = false;
        backend.States[filePath] = (0, null);

        var results = await Task.WhenAll(first, second);
        Assert.Equal([true, true], results);
        Assert.Equal(1, backend.StartCalls);
        Assert.Equal(2, readyCalls);
        Assert.Equal(BackgroundTaskState.Completed, tasks.Tasks[0].State);
        Assert.Contains(CloudItemState.Downloading, states);
        Assert.Equal(CloudItemState.Local, states[^1]);
    }

    [Fact]
    public async Task CancelBackgroundTaskSuppressesCallbackAndRestoresCloudState()
    {
        var filePath = Path.Combine(_root, "large.zip");
        var backend = new FakeBackend { ICloudDrivePath = _root };
        backend.Dataless[filePath] = true;
        backend.States[filePath] = (2, null);
        var tasks = new FakeTaskManager();
        var states = new List<CloudItemState>();
        using var service = new MacCloudDriveService(backend, tasks, dispatchToUi: a => a(), pollDelaysMs: [20]);
        service.ItemStateChanged += (_, s) => states.Add(s);

        var readyCalled = false;
        var download = service.EnsureDownloadedAsync(filePath, () => { readyCalled = true; return Task.CompletedTask; });

        Assert.Single(tasks.Tasks);
        tasks.CancelTask(tasks.Tasks[0].Id);

        var ok = await download;
        Assert.False(ok);
        Assert.False(readyCalled);
        Assert.Equal(BackgroundTaskState.Cancelled, tasks.Tasks[0].State);
        Assert.Equal(CloudItemState.CloudOnly, states[^1]);
    }

    [Fact]
    public async Task OpenEntryInterceptsCloudFileWithoutTouchingStatusText()
    {
        var filePath = Path.Combine(_root, "notes.txt");
        File.WriteAllText(filePath, "hello");
        var backend = new FakeBackend { ICloudDrivePath = _root };
        backend.Dataless[filePath] = true;
        backend.States[filePath] = (2, null);
        var tasks = new FakeTaskManager();
        using var cloud = new MacCloudDriveService(backend, tasks, dispatchToUi: a => a(), pollDelaysMs: [20]);

        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files);
        vm.SetCloudDriveServiceForTests(cloud);
        vm.StatusText = "initial";

        var entry = new FileSystemEntry { FullPath = filePath, Name = "notes.txt", IsCloudOnly = true };
        await vm.OpenEntryAsync(entry);

        Assert.Equal("initial", vm.StatusText);
        Assert.Single(tasks.Tasks);
        Assert.Equal(BackgroundTaskKind.CloudDownload, tasks.Tasks[0].Kind);

        tasks.CancelTask(tasks.Tasks[0].Id);
        await Task.Delay(40);
    }

    [Fact]
    public void NormalizeLocationsOrderPlacesICloudAboveNetworkForLegacyOrders()
    {
        Assert.Equal(["disks", "icloud", "network", "applications", "trash"],
            FileListViewModel.DefaultSidebarLocationsItemOrder);

        var migrated = FileListViewModel.NormalizeLocationsOrder("disks,network,applications,trash");
        Assert.Equal(["disks", "icloud", "network", "applications", "trash"], migrated);

        var custom = FileListViewModel.NormalizeLocationsOrder("disks,applications,trash,network");
        Assert.Equal(["disks", "applications", "trash", "icloud", "network"], custom);

        var explicitOrder = FileListViewModel.NormalizeLocationsOrder("disks,network,icloud,applications,trash");
        Assert.Equal(["disks", "network", "icloud", "applications", "trash"], explicitOrder);
    }

    [Fact]
    public async Task NoOpCloudDriveServicePassesThrough()
    {
        var service = NoOpCloudDriveService.Instance;
        Assert.False(service.IsSupported);
        Assert.Null(service.ICloudDrivePath);
        Assert.False(service.IsCloudOnly("any"));
        Assert.False(service.ShouldBlockAction(new FileSystemEntry { IsCloudOnly = true, IsCloudDownloading = true }, CloudFileAction.Open));
        Assert.True(await service.EnsureDownloadedAsync("any"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }
}
