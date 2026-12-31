using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class CopyPathCompletionParityTests : IDisposable
{
    private readonly string _work =
        Directory.CreateTempSubdirectory("fk-awaui-copy-path-").FullName;
    private readonly FeatureAccessService? _previousFeatureAccess;
    private readonly IServiceProvider? _previousServices;
    private readonly bool _previousShuttingDown;
    private readonly FeatureAccessService _featureAccess;
    private readonly FakeClipboardService _clipboard = new();
    private readonly FakeFiles _files;
    private readonly ServiceProvider _services;
    private readonly FileListViewModel _fileList;
    private readonly MainWindowViewModel _viewModel;
    private readonly MainShellView _shell;

    public CopyPathCompletionParityTests()
    {
        _previousFeatureAccess = FeatureAccess.Current;
        _previousServices = App.Services;
        _previousShuttingDown = App.IsShuttingDown;
        App.IsShuttingDown = false;
        App.ResetSessionStateForTests();
        _featureAccess = new FeatureAccessService(subscription: null, store: null, enabled: false);
        FeatureAccess.Current = _featureAccess;

        _files = new FakeFiles(_work);
        _fileList = CreateFileList(_files, _clipboard);
        _services = new ServiceCollection()
            .AddSingleton<IFileService>(_files)
            .AddSingleton<IClipboardService>(_clipboard)
            .AddSingleton<IBackgroundTaskManager>(new InertTaskManager())
            .BuildServiceProvider();
        App.Services = _services;
        _viewModel = new MainWindowViewModel(_fileList);
        _shell = new MainShellView(
            _viewModel,
            _services,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: _work,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);
    }

    public void Dispose()
    {
        _shell.DisposeSessionForTests();
        _services.Dispose();
        _fileList.Dispose();
        _featureAccess.Dispose();
        _files.Dispose();
        App.Services = _previousServices!;
        FeatureAccess.Current = _previousFeatureAccess;
        App.IsShuttingDown = _previousShuttingDown;
        App.ResetSessionStateForTests();
        try
        {
            if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of isolated test data.
        }
    }

    [Fact]
    public async Task ContextMenuCopyPath_WaitsForClipboard_ForAllSelectedEntries()
    {
        await ReadyAsync();
        var folder = _fileList.Entries.Single(e => e.Name == "Project Folder");
        var file = _fileList.Entries.Single(e => e.Name == "notes.txt");
        _fileList.SetSelection([folder, file]);
        SyncSelectionToShell();

        var menu = BuildShellFileMenu(file);
        var copyPath = Assert.Single(menu, m => m.Label == "复制路径");
        var expected = string.Join(Environment.NewLine, folder.FullPath, file.FullPath);

        _fileList.StatusText = "before-copy";
        var baseline = ToastIds();
        copyPath.OnClick();

        Assert.Equal(expected, _clipboard.LastText);
        Assert.Equal(1, _clipboard.WriteCount);
        await Task.Delay(30);
        Assert.DoesNotContain(NewToasts(baseline), t => t.Kind == "success" && t.Message.Contains("路径"));
        Assert.Equal("before-copy", _fileList.StatusText);

        _clipboard.CompleteNext();
        await WaitUntilAsync(() => NewToasts(baseline).Any(t =>
            t.Kind == "success" && t.Message == "已复制 2 条路径"));
        Assert.Equal(LocalizationText.Get("已复制路径"), _fileList.StatusText);

        _fileList.StatusText = "before-failure";
        var failureBaseline = ToastIds();
        copyPath.OnClick();
        _clipboard.FailNext(new InvalidOperationException("clipboard unavailable"));
        await WaitUntilUiAsync(() => NewToasts(failureBaseline).Any(t =>
            t.Kind == "error" && t.Message.Contains("clipboard unavailable")));
        Assert.DoesNotContain(NewToasts(failureBaseline), t =>
            t.Kind == "success" && t.Message.Contains("路径"));
        Assert.Equal("before-failure", _fileList.StatusText);
    }

    [Fact]
    public async Task ShortcutCopyPath_WaitsForClipboard_ForMultiSelectionAndCurrentPathFallback()
    {
        await ReadyAsync();
        Assert.Equal("Files", _shell.ActivePageForTests);
        var folder = _fileList.Entries.Single(e => e.Name == "Project Folder");
        var file = _fileList.Entries.Single(e => e.Name == "notes.txt");
        var primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        var expected = string.Join(Environment.NewLine, folder.FullPath, file.FullPath);

        _fileList.SetSelection([folder, file]);
        _fileList.StatusText = "before-shortcut";
        _shell.HandleGlobalKeyDownForTests("c", primary | KeyModifiers.Shift, isTextInput: false);
        Assert.Equal(expected, _clipboard.LastText);
        await Task.Delay(30);
        Assert.Equal("before-shortcut", _fileList.StatusText);
        _clipboard.CompleteNext();
        await WaitUntilAsync(() => _fileList.StatusText == LocalizationText.Get("已复制路径"));

        _fileList.ClearSelection();
        _fileList.StatusText = "before-empty-selection";
        _shell.HandleGlobalKeyDownForTests("c", primary | KeyModifiers.Shift, isTextInput: false);
        Assert.Equal(_fileList.CurrentPath, _clipboard.LastText);
        Assert.Equal("before-empty-selection", _fileList.StatusText);
        _clipboard.CompleteNext();
        await WaitUntilAsync(() => _fileList.StatusText == LocalizationText.Get("已复制路径"));
    }

    [Fact]
    public async Task ContextMenuBuilderFallbackCopyPath_WaitsForClipboard_AndJoinsWithEnvironmentNewLine()
    {
        await ReadyAsync();
        var folder = _fileList.Entries.Single(e => e.Name == "Project Folder");
        var file = _fileList.Entries.Single(e => e.Name == "notes.txt");
        var expected = string.Join(Environment.NewLine, folder.FullPath, file.FullPath);
        var ctx = new ContextMenuContext
        {
            FileList = _fileList,
            Services = _services,
            SelectedEntries = [folder, file],
            TargetEntry = file
        };
        var menu = AwContextMenuBuilder.BuildFileMenu(ctx);
        var copyPath = Assert.Single(menu, m => m.Label == "复制路径");
        var baseline = ToastIds();

        copyPath.OnClick();
        Assert.Equal(expected, _clipboard.LastText);
        await Task.Delay(30);
        Assert.DoesNotContain(NewToasts(baseline), t => t.Kind == "success" && t.Message.Contains("路径"));

        _clipboard.CompleteNext();
        await WaitUntilAsync(() => NewToasts(baseline).Any(t =>
            t.Kind == "success" && t.Message == "已复制 2 条路径"));
    }

    [Fact]
    public async Task FileGalleryCopyPathFallback_WaitsForClipboardSuccessAndReportsFailure()
    {
        await ReadyAsync();
        var fileEntry = _fileList.Entries.Single(e => e.Name == "notes.txt");
        var view = new FileGalleryView
        {
            Entries = [fileEntry],
            SelectedEntry = fileEntry,
            ClipboardService = _clipboard
        };

        var copyPath = FindGalleryActionButton(view.RenderNodeTree(), "copy-path");
        Assert.NotNull(copyPath);
        var baseline = ToastIds();

        copyPath!.OnClick!(default!);
        Assert.Equal(fileEntry.FullPath, _clipboard.LastText);
        Assert.Equal(1, _clipboard.WriteCount);
        await Task.Delay(30);
        Assert.DoesNotContain(NewToasts(baseline), t => t.Kind == "success" && t.Message.Contains("路径"));

        _clipboard.CompleteNext();
        await WaitUntilUiAsync(() => NewToasts(baseline).Any(t =>
            t.Kind == "success" && t.Message == "已复制路径"));
        Assert.DoesNotContain(NewToasts(baseline), t =>
            t.Kind == "error" && t.Message.Contains("复制失败"));

        var failureBaseline = ToastIds();
        copyPath.OnClick!(default!);
        _clipboard.FailNext(new InvalidOperationException("clipboard unavailable"));
        await WaitUntilUiAsync(() => NewToasts(failureBaseline).Any(t =>
            t.Kind == "error" && t.Message.Contains("clipboard unavailable")));
        Assert.Contains(NewToasts(failureBaseline), t =>
            t.Kind == "error" && t.Message.Contains("复制失败"));
        Assert.DoesNotContain(NewToasts(failureBaseline), t =>
            t.Kind == "success" && t.Message.Contains("路径"));
    }

    [Fact]
    public async Task SuperPreviewCopyPathAction_WaitsForClipboardBeforeSuccess()
    {
        await ReadyAsync();
        var fileEntry = _fileList.Entries.Single(e => e.Name == "notes.txt");
        var bar = BuildPreviewActionBarForTest(fileEntry);
        Assert.True(bar.State.ShowCopyPath);
        var baseline = ToastIds();

        bar.CopyPathClicked!();
        Assert.Equal(fileEntry.FullPath, _clipboard.LastText);
        await Task.Delay(30);
        Assert.DoesNotContain(NewToasts(baseline), t => t.Kind == "success" && t.Message.Contains("路径"));

        _clipboard.CompleteNext();
        await WaitUntilAsync(() => NewToasts(baseline).Any(t =>
            t.Kind == "success" && t.Message == "已复制文件路径"));
    }

    [Fact]
    public async Task MainShellGalleryProductionEntry_CopyPathUsesUnifiedFeedbackWithoutDoubleToast()
    {
        await ReadyAsync();
        var fileEntry = _fileList.Entries.Single(e => e.Name == "notes.txt");
        _fileList.SetViewMode(ViewMode.Gallery);
        _fileList.SetSelection([fileEntry], anchor: fileEntry);

        var gallery = FindGalleryView(_shell.BuildForTests());
        Assert.NotNull(gallery);
        Assert.NotNull(gallery!.OnCopyPath);
        var copyPath = FindGalleryActionButton(gallery.RenderNodeTree(), "copy-path");
        Assert.NotNull(copyPath);

        _fileList.StatusText = "before-gallery-copy";
        var baseline = ToastIds();
        copyPath!.OnClick!(default!);
        Assert.Equal(fileEntry.FullPath, _clipboard.LastText);
        Assert.Equal(1, _clipboard.WriteCount);
        await Task.Delay(30);
        Assert.DoesNotContain(NewToasts(baseline), t =>
            t.Kind == "success" && t.Message.Contains("路径"));
        Assert.Equal("before-gallery-copy", _fileList.StatusText);

        _clipboard.CompleteNext();
        await WaitUntilAsync(() => NewToasts(baseline).Any(t =>
            t.Kind == "success" && t.Message == "已复制完整路径"));
        var pathToasts = NewToasts(baseline).Where(t => t.Message.Contains("路径")).ToArray();
        Assert.Single(pathToasts);
        Assert.Equal("已复制完整路径", pathToasts[0].Message);
        Assert.Equal(LocalizationText.Get("已复制路径"), _fileList.StatusText);

        _fileList.StatusText = "before-gallery-failure";
        var failureBaseline = ToastIds();
        copyPath.OnClick!(default!);
        _clipboard.FailNext(new InvalidOperationException("gallery clipboard unavailable"));
        await WaitUntilUiAsync(() => NewToasts(failureBaseline).Any(t =>
            t.Kind == "error" && t.Message.Contains("gallery clipboard unavailable")));
        Assert.DoesNotContain(NewToasts(failureBaseline), t =>
            t.Kind == "success" && t.Message.Contains("路径"));
        Assert.Equal("before-gallery-failure", _fileList.StatusText);
    }

    [Fact]
    public async Task SuperPreviewCopyPathVisibility_RequiresClipboardAndLocalOrArchivePath()
    {
        await ReadyAsync();
        var localEntry = _fileList.Entries.Single(e => e.Name == "notes.txt");
        var remoteEntry = new FileSystemEntry
        {
            Name = "notes.txt",
            FullPath = "remote://server/share/notes.txt",
            Extension = ".txt",
            IconKey = "file-text",
            IsVirtual = true
        };
        var archiveEntry = new FileSystemEntry
        {
            Name = "member.txt",
            FullPath = ArchivePathHelper.Build("/synthetic/archive.zip", "member.txt"),
            Extension = ".txt",
            IconKey = "file-text",
            IsVirtual = true
        };

        Assert.True(BuildPreviewActionBarForTest(localEntry).State.ShowCopyPath);
        Assert.True(BuildPreviewActionBarForTest(archiveEntry).State.ShowCopyPath);
        Assert.False(BuildPreviewActionBarForTest(remoteEntry).State.ShowCopyPath);

        var originalServices = App.Services;
        using var noClipboardServices = new ServiceCollection().BuildServiceProvider();
        try
        {
            App.Services = noClipboardServices;
            Assert.False(BuildPreviewActionBarForTest(localEntry).State.ShowCopyPath);
            Assert.False(BuildPreviewActionBarForTest(archiveEntry).State.ShowCopyPath);
        }
        finally
        {
            App.Services = originalServices;
        }
    }

    [Fact]
    public void JoinCopiedPaths_HandlesWindowsCrlfAndMultipleSelectedEntries()
    {
        var folder = new FileSystemEntry { FullPath = "/virtual/Project Folder", IsDirectory = true };
        var file = new FileSystemEntry { FullPath = "/virtual/notes.txt" };
        Assert.Equal("/virtual/Project Folder\r\n/virtual/notes.txt",
            FileListViewModel.JoinCopiedPaths([folder, file], "\r\n"));
        Assert.Equal($"/virtual/Project Folder{Environment.NewLine}/virtual/notes.txt",
            FileListViewModel.JoinCopiedPaths([folder, file], Environment.NewLine));
    }

    private async Task ReadyAsync()
    {
        await _shell.RestoredFolderTabsTask;
        await WaitUntilAsync(() => _fileList.Entries.Count == 3);
    }

    private void SyncSelectionToShell()
    {
        var sync = typeof(MainShellView).GetMethod(
            "SyncSelectionFromFileList", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("SyncSelectionFromFileList not found.");
        sync.Invoke(_shell, [_fileList]);
    }

    private IReadOnlyList<ContextMenuEntry> BuildShellFileMenu(FileSystemEntry target)
    {
        var build = typeof(MainShellView).GetMethod(
            "BuildMenuContext", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BuildMenuContext not found.");
        var ctx = (ContextMenuContext)build.Invoke(_shell, [_fileList, target])!;
        return AwContextMenuBuilder.BuildFileMenu(ctx);
    }

    private static PreviewActionBar BuildPreviewActionBarForTest(FileSystemEntry entry)
    {
        var view = new SuperPreviewView(entry, () => { });
        var buildActionBar = typeof(SuperPreviewView).GetMethod(
            "BuildPreviewActionBar", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BuildPreviewActionBar not found.");
        return (PreviewActionBar)buildActionBar.Invoke(view,
            [entry, Path.GetExtension(entry.Name), false, false, false, false, false])!;
    }

    private static FileGalleryView? FindGalleryView(Node? node)
    {
        if (node is FileGalleryView gallery)
            return gallery;
        if (node is WorkspacePaneGrid grid)
        {
            foreach (var pane in grid.Panes)
            {
                if (FindGalleryView(pane) is { } found)
                    return found;
            }
            return null;
        }
        if (node is Div div)
        {
            foreach (var child in div.Children)
            {
                if (FindGalleryView(child) is { } found)
                    return found;
            }
            return null;
        }
        if (node is AwBackdropGlassSurface glass)
            return FindGalleryView(glass.Child);
        return null;
    }

    private static Div FindGalleryActionButton(Node? node, string action)
    {
        if (node is Div div)
        {
            string? current = null;
            try { current = div.Attributes["data-action"]; } catch (KeyNotFoundException) { }
            if (string.Equals(current, action, StringComparison.Ordinal))
                return div;

            foreach (var child in div.Children)
            {
                if (FindGalleryActionButton(child, action) is { } found)
                    return found;
            }
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            return FindGalleryActionButton(glass.Child, action);
        }
        return null!;
    }

    private static HashSet<long> ToastIds()
        => ToastManager.Snapshot().Select(t => t.Id).ToHashSet();

    private static IReadOnlyList<ToastItem> NewToasts(HashSet<long> before)
        => ToastManager.Snapshot().Where(t => !before.Contains(t.Id)).ToArray();

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        Assert.True(predicate(), "Timed out waiting for copy path completion.");
    }

    private static async Task WaitUntilUiAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await Dispatcher.UIThread.InvokeAsync(predicate))
                return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        Assert.True(await Dispatcher.UIThread.InvokeAsync(predicate), "Timed out waiting for UI copy feedback.");
    }

    private static FileListViewModel CreateFileList(FakeFiles files, IClipboardService clipboard)
        => new(
            new NavigationViewModel(files),
            new FileOpsViewModel(clipboardService: clipboard, fileService: files),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(isAnalysisSupported: false),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            files,
            clipboardService: clipboard);

    private sealed class FakeClipboardService : IClipboardService
    {
        private readonly ConcurrentQueue<TaskCompletionSource<bool>> _pending = new();
        private int _writeCount;

        public string? LastText { get; private set; }
        public int WriteCount => Volatile.Read(ref _writeCount);

        public bool HasClipboardFiles => false;
        public bool HasPasteableContent => false;
        public void CopyFiles(string[] paths) { }
        public void CutFiles(string[] paths, FileTag? sourceTag = null) { }
        public Task PasteFilesAsync(string targetDirectory) => Task.CompletedTask;
        public ClipboardPasteKind GetPasteKind() => ClipboardPasteKind.None;
        public bool TryAdoptExternalFiles() => false;
        public ClipboardImageData? ReadExternalImage() => null;
        public ClipboardEntry? GetClipboardEntry() => null;
        public void Clear() { }

        public Task CopyTextAsync(string text)
        {
            LastText = text;
            Interlocked.Increment(ref _writeCount);
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Enqueue(completion);
            return completion.Task;
        }

        public void CompleteNext()
        {
            if (!_pending.TryDequeue(out var completion))
                throw new InvalidOperationException("No pending clipboard write.");
            completion.TrySetResult(true);
        }

        public void FailNext(Exception error)
        {
            if (!_pending.TryDequeue(out var completion))
                throw new InvalidOperationException("No pending clipboard write.");
            completion.TrySetException(error);
        }
    }

    private sealed class FakeFiles : IFileService, IDisposable
    {
        private readonly FileSystemEntry[] _entries;

        public string Work { get; }
        public string HomeDirectory => Work;
        public string RootDirectory => Path.GetPathRoot(Work)!;
        public string TrashDirectory => Path.Combine(Work, "fake-trash");

        public FakeFiles(string work)
        {
            Work = work;
            Directory.CreateDirectory(work);
            var folderPath = Path.Combine(work, "Project Folder");
            Directory.CreateDirectory(folderPath);
            var notesPath = Path.Combine(work, "notes.txt");
            var otherPath = Path.Combine(work, "other.txt");
            File.WriteAllText(notesPath, "notes");
            File.WriteAllText(otherPath, "other");
            _entries =
            [
                new FileSystemEntry
                {
                    FullPath = folderPath, Name = "Project Folder", IsDirectory = true, IconKey = "folder"
                },
                new FileSystemEntry
                {
                    FullPath = notesPath, Name = "notes.txt", Extension = ".txt", Size = 5, IconKey = "file-text"
                },
                new FileSystemEntry
                {
                    FullPath = otherPath, Name = "other.txt", Extension = ".txt", Size = 5, IconKey = "file-text"
                }
            ];
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Work)) Directory.Delete(Work, recursive: true); } catch { }
        }

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(
            string path, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>(
                path == Work ? _entries : []);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken ct = default)
        {
            if (path == Work) yield return _entries;
            await Task.CompletedTask;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult(_entries.FirstOrDefault(e => e.FullPath == path));

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(path == Work || _entries.Any(e => e.FullPath == path));

        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? RootDirectory;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task ResolveAppIconsAsync(
            IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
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
        public Task MoveWithProgressAsync(
            IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
            => throw Forbidden();

        private static InvalidOperationException Forbidden()
            => new("Test must not perform real file operations");
    }

    private sealed class InertTaskManager : IBackgroundTaskManager
    {
        public IReadOnlyList<BackgroundTaskInfo> Tasks => [];
        public event Action? TasksChanged;
        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null) => throw Inert();
        public BackgroundTaskInfo AddTask(
            string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null,
            Func<Task>? retryAction = null) => throw Inert();
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) => throw Inert();
        public void CompleteTask(string taskId) => throw Inert();
        public void FailTask(string taskId, string error, string? errorDetail = null) => throw Inert();
        public void CancelTask(string taskId) => throw Inert();
        public void RetryTask(string taskId) => throw Inert();
        public void MinimizeTask(string taskId) => throw Inert();
        public void RemoveTask(string taskId) => throw Inert();
        private static InvalidOperationException Inert() => new("No tasks may execute");
    }
}
