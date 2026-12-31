using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class WindowsClipboardTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _srcDir;
    private readonly string _dstDir;
    private readonly FakeFileService _fileService;
    private readonly FakeDirectoryChangeNotifier _notifier;
    private readonly FakeWindowsClipboardBackend _backend;
    private readonly AwWindowsClipboardService _sut;

    public WindowsClipboardTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "fkfinder-win-clipboard-tests-" + Guid.NewGuid().ToString("N"));
        _srcDir = Path.Combine(_tempRoot, "src");
        _dstDir = Path.Combine(_tempRoot, "dst");
        Directory.CreateDirectory(_srcDir);
        Directory.CreateDirectory(_dstDir);

        _fileService = new FakeFileService(_tempRoot);
        _notifier = new FakeDirectoryChangeNotifier();
        _backend = new FakeWindowsClipboardBackend();
        _sut = new AwWindowsClipboardService(_fileService, _notifier, _backend);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore best-effort temp cleanup failures.
        }
    }

    private string CreateSampleFile(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task CopyFiles_NormalizesDeduplicates_PastesAndNotifiesTarget()
    {
        var fileA = CreateSampleFile(_srcDir, "a.txt", "alpha");

        _sut.CopyFiles(["relative.txt", "", fileA, fileA]);

        Assert.True(_sut.HasClipboardFiles);
        Assert.True(_sut.HasPasteableContent);
        Assert.Equal(ClipboardPasteKind.InAppFiles, _sut.GetPasteKind());
        Assert.False(_backend.LastWriteWasCut);
        Assert.Equal([fileA], _sut.GetClipboardEntry()!.SourcePaths);

        await _sut.PasteFilesAsync(_dstDir);

        Assert.True(File.Exists(fileA));
        Assert.Equal("alpha", File.ReadAllText(Path.Combine(_dstDir, "a.txt")));
        Assert.True(_sut.HasClipboardFiles);
        Assert.Single(_notifier.Notifications);
        Assert.Equal([_dstDir], _notifier.Notifications[0]);
    }

    [Fact]
    public async Task CutFiles_Success_MovesWithOverwriteFalse_ClearsEntryBeforeNotify_AndNotifiesBothDirs()
    {
        var fileA = CreateSampleFile(_srcDir, "move.txt", "payload");
        bool? hasFilesDuringNotify = null;
        _notifier.OnNotify = _ => hasFilesDuringNotify = _sut.HasClipboardFiles;

        _sut.CutFiles([fileA]);

        Assert.True(_backend.LastWriteWasCut);
        Assert.Equal(ClipboardOperation.Cut, _sut.GetClipboardEntry()!.Operation);

        await _sut.PasteFilesAsync(_dstDir);

        Assert.False(File.Exists(fileA));
        Assert.Equal("payload", File.ReadAllText(Path.Combine(_dstDir, "move.txt")));
        Assert.False(_sut.HasClipboardFiles);
        Assert.Null(_sut.GetClipboardEntry());
        Assert.False(hasFilesDuringNotify);
        Assert.Single(_fileService.MoveCalls);
        Assert.False(_fileService.MoveCalls[0].Overwrite);

        Assert.Single(_notifier.Notifications);
        Assert.Contains(_dstDir, _notifier.Notifications[0], PlatformPath.Comparer);
        Assert.Contains(_srcDir, _notifier.Notifications[0], PlatformPath.Comparer);
    }

    [Fact]
    public async Task CutFiles_ConflictOnFirstFile_PreservesSourceAndClipboardEntry_WithoutNotifying()
    {
        var srcFile = CreateSampleFile(_srcDir, "same.txt", "source-content");
        var existingDst = CreateSampleFile(_dstDir, "same.txt", "existing-content");

        _sut.CutFiles([srcFile]);

        await Assert.ThrowsAsync<IOException>(() => _sut.PasteFilesAsync(_dstDir));

        Assert.True(File.Exists(srcFile));
        Assert.Equal("source-content", File.ReadAllText(srcFile));
        Assert.Equal("existing-content", File.ReadAllText(existingDst));
        Assert.True(_sut.HasClipboardFiles);
        var entry = _sut.GetClipboardEntry();
        Assert.NotNull(entry);
        Assert.Equal(ClipboardOperation.Cut, entry!.Operation);
        Assert.Equal([srcFile], entry.SourcePaths);
        Assert.Empty(_notifier.Notifications);
    }

    [Fact]
    public async Task CutFiles_PartialFailure_PreservesUnmovedCutSourceAndNotifiesCompletedDirs()
    {
        var file1 = CreateSampleFile(_srcDir, "ok.txt", "first");
        var file2 = CreateSampleFile(_srcDir, "conflict.txt", "second");
        var existingConflict = CreateSampleFile(_dstDir, "conflict.txt", "keep-existing");

        _sut.CutFiles([file1, file2]);

        await Assert.ThrowsAsync<IOException>(() => _sut.PasteFilesAsync(_dstDir));

        Assert.False(File.Exists(file1));
        Assert.Equal("first", File.ReadAllText(Path.Combine(_dstDir, "ok.txt")));
        Assert.True(File.Exists(file2));
        Assert.Equal("second", File.ReadAllText(file2));
        Assert.Equal("keep-existing", File.ReadAllText(existingConflict));

        var entry = _sut.GetClipboardEntry();
        Assert.NotNull(entry);
        Assert.Equal(ClipboardOperation.Cut, entry!.Operation);
        Assert.Equal([file2], entry.SourcePaths);

        Assert.Single(_notifier.Notifications);
        Assert.Contains(_dstDir, _notifier.Notifications[0], PlatformPath.Comparer);
        Assert.Contains(_srcDir, _notifier.Notifications[0], PlatformPath.Comparer);
    }

    [Fact]
    public async Task SequenceChange_ToExternalText_InvalidatesInAppFiles_AndAvoidsStalePaste()
    {
        var fileA = CreateSampleFile(_srcDir, "stale.txt", "old");
        _sut.CopyFiles([fileA]);

        _backend.SetExternalText("copied elsewhere");

        Assert.False(_sut.HasClipboardFiles);
        Assert.Null(_sut.GetClipboardEntry());
        Assert.Equal(ClipboardPasteKind.None, _sut.GetPasteKind());
        Assert.False(_sut.HasPasteableContent);

        await _sut.PasteFilesAsync(_dstDir);

        Assert.False(File.Exists(Path.Combine(_dstDir, "stale.txt")));
        Assert.Empty(_fileService.CopyCalls);
        Assert.Empty(_notifier.Notifications);
    }

    [Fact]
    public async Task SequenceChange_ToExternalFiles_AdoptsNewFilesInsteadOfStaleInAppEntry()
    {
        var fileA = CreateSampleFile(_srcDir, "old.txt", "old");
        var fileB = CreateSampleFile(_srcDir, "fresh.txt", "fresh");
        _sut.CopyFiles([fileA]);

        _backend.SetExternalFiles([fileB], isCut: true);

        Assert.Equal(ClipboardPasteKind.ExternalFiles, _sut.GetPasteKind());

        await _sut.PasteFilesAsync(_dstDir);

        Assert.True(File.Exists(fileA));
        Assert.False(File.Exists(Path.Combine(_dstDir, "old.txt")));
        Assert.False(File.Exists(fileB));
        Assert.Equal("fresh", File.ReadAllText(Path.Combine(_dstDir, "fresh.txt")));
        Assert.False(_sut.HasClipboardFiles);
    }

    [Fact]
    public void TryAdoptExternalFiles_SequenceChangesMidRead_RejectsTornSnapshot()
    {
        var fileA = CreateSampleFile(_srcDir, "race.txt", "data");
        _backend.SetExternalFiles([fileA], isCut: false);
        _backend.OnTryReadFiles = () => _backend.AdvanceSequence();

        var adopted = _sut.TryAdoptExternalFiles();

        Assert.False(adopted);
        Assert.Null(_sut.GetClipboardEntry());
    }

    [Fact]
    public void ExternalPasteKindDetection_CachesProbePerSequence_AndReadsExternalImage()
    {
        Assert.Equal(ClipboardPasteKind.None, _sut.GetPasteKind());
        Assert.False(_sut.HasPasteableContent);

        var pngSample = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
        _backend.SetExternalImage(pngSample);

        Assert.Equal(ClipboardPasteKind.Image, _sut.GetPasteKind());
        Assert.True(_sut.HasPasteableContent);
        var probeCountAfterFirst = _backend.HasImageCalls;

        Assert.Equal(ClipboardPasteKind.Image, _sut.GetPasteKind());
        Assert.Equal(probeCountAfterFirst, _backend.HasImageCalls);

        var image = _sut.ReadExternalImage();
        Assert.NotNull(image);
        Assert.Equal(pngSample, ReadFirstProperty<byte[]>(image!));
        Assert.Contains(".png", ReadStringProperties(image!));

        _backend.SetExternalText("no-image");
        Assert.Null(_sut.ReadExternalImage());

        var extFile = CreateSampleFile(_srcDir, "ext.txt", "x");
        _backend.SetExternalFiles([extFile], isCut: false);
        Assert.Equal(ClipboardPasteKind.ExternalFiles, _sut.GetPasteKind());
    }

    private static T? ReadFirstProperty<T>(object instance) where T : class
        => instance.GetType().GetProperties()
            .FirstOrDefault(p => p.PropertyType == typeof(T))
            ?.GetValue(instance) as T;

    private static IEnumerable<string?> ReadStringProperties(object instance)
        => instance.GetType().GetProperties()
            .Where(p => p.PropertyType == typeof(string))
            .Select(p => p.GetValue(instance) as string);

    [Fact]
    public async Task CopyImageAsync_WritesPngAndInvalidatesInAppEntry_IgnoresEmpty()
    {
        var fileA = CreateSampleFile(_srcDir, "keep.txt", "k");
        _sut.CopyFiles([fileA]);

        await _sut.CopyImageAsync([]);
        Assert.True(_sut.HasClipboardFiles);
        Assert.Equal(0, _backend.TryWritePngImageCalls);

        var png = new byte[] { 137, 80, 78, 71, 9, 8, 7 };
        await _sut.CopyImageAsync(png);

        Assert.Equal(1, _backend.TryWritePngImageCalls);
        Assert.Equal(png, _backend.LastWrittenPng);
        Assert.False(_sut.HasClipboardFiles);
        Assert.Equal(ClipboardPasteKind.Image, _sut.GetPasteKind());
    }

    [Fact]
    public async Task CopyTextAsync_UsesNativeFirst_FallsBackToAwAuiWhenNativeFails()
    {
        var fileA = CreateSampleFile(_srcDir, "a.txt", "a");
        _sut.CopyFiles([fileA]);

        await _sut.CopyTextAsync("native-text");

        Assert.Equal(1, _backend.TryWriteTextCalls);
        Assert.Equal(0, _backend.TryWriteTextFallbackCalls);
        Assert.Equal("native-text", _backend.LastWrittenText);
        Assert.False(_sut.HasClipboardFiles);

        _sut.CopyFiles([fileA]);
        _backend.WriteTextResult = false;
        _backend.WriteTextFallbackResult = true;

        await _sut.CopyTextAsync("fallback-text");

        Assert.Equal(2, _backend.TryWriteTextCalls);
        Assert.Equal(1, _backend.TryWriteTextFallbackCalls);
        Assert.Equal("fallback-text", _backend.LastFallbackText);
        Assert.False(_sut.HasClipboardFiles);

        _sut.CopyFiles([fileA]);
        _backend.WriteTextResult = false;
        _backend.WriteTextFallbackResult = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.CopyTextAsync("failed-text"));
        Assert.True(_sut.HasClipboardFiles);
    }

    [Fact]
    public async Task CopyTextAsync_WaitsForFallbackCompletion_BeforeReturning()
    {
        var fileA = CreateSampleFile(_srcDir, "delayed-text.txt", "d");
        _sut.CopyFiles([fileA]);
        _backend.WriteTextResult = false;
        _backend.FallbackCompletion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = _sut.CopyTextAsync("pending-text");

        Assert.False(pending.IsCompleted);
        Assert.True(_sut.HasClipboardFiles);
        _backend.FallbackCompletion.SetResult(true);
        await pending;
        Assert.False(_sut.HasClipboardFiles);
        Assert.Equal("pending-text", _backend.LastFallbackText);
    }

    [Fact]
    public async Task CopyFilesAsync_PublishesWhenUnchanged_AbortsOnSequenceOrVersionChange()
    {
        var fileA = CreateSampleFile(_srcDir, "delayed.txt", "d");
        var gate = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = _sut.CopyFilesAsync(() => gate.Task);
        Assert.NotNull(_sut.PendingFileCopy);
        Assert.True(_sut.HasPasteableContent);

        gate.SetResult([fileA]);
        Assert.True(await pending);
        Assert.Null(_sut.PendingFileCopy);
        Assert.Equal([fileA], _sut.GetClipboardEntry()!.SourcePaths);

        // External clipboard write during prepare aborts publication.
        var fileB = CreateSampleFile(_srcDir, "late.txt", "l");
        var gate2 = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending2 = _sut.CopyFilesAsync(() => gate2.Task);
        _backend.SetExternalText("external takeover");
        gate2.SetResult([fileB]);

        Assert.False(await pending2);
        Assert.Null(_sut.PendingFileCopy);
        Assert.Null(_sut.GetClipboardEntry());

        // Newer CopyFilesAsync supersedes older one without clobbering PendingFileCopy.
        var gate3 = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate4 = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending3 = _sut.CopyFilesAsync(() => gate3.Task);
        var pending4 = _sut.CopyFilesAsync(() => gate4.Task);
        gate3.SetResult([fileA]);

        Assert.False(await pending3);
        Assert.Same(pending4, _sut.PendingFileCopy);

        gate4.SetResult([fileB]);
        Assert.True(await pending4);
        Assert.Null(_sut.PendingFileCopy);
        Assert.Equal([fileB], _sut.GetClipboardEntry()!.SourcePaths);
    }

    [Fact]
    public async Task CopyFilesAsync_DispatchesToUiThreadWhenRequested()
    {
        var fileA = CreateSampleFile(_srcDir, "ui.txt", "u");
        _backend.NeedsUiDispatchFlag = true;

        var ok = await _sut.CopyFilesAsync(() => Task.FromResult(new[] { fileA }));

        Assert.True(ok);
        Assert.Equal(1, _backend.UiDispatchCalls);
        Assert.Equal([fileA], _sut.GetClipboardEntry()!.SourcePaths);
    }

    [Fact]
    public async Task CopyFiles_WhenNativeWriteFails_StillSupportsInAppPaste()
    {
        var fileA = CreateSampleFile(_srcDir, "inapp.txt", "only-in-app");
        _backend.WriteFilesResult = false;

        _sut.CopyFiles([fileA]);

        Assert.True(_sut.HasClipboardFiles);
        Assert.Equal(ClipboardPasteKind.InAppFiles, _sut.GetPasteKind());

        await _sut.PasteFilesAsync(_dstDir);

        Assert.Equal("only-in-app", File.ReadAllText(Path.Combine(_dstDir, "inapp.txt")));
    }

    private sealed class FakeWindowsClipboardBackend : IWindowsClipboardBackend
    {
        private uint _sequence = 1;
        private string[]? _files;
        private bool _isCut;
        private byte[]? _imagePng;

        public bool WriteFilesResult { get; set; } = true;
        public bool WriteTextResult { get; set; } = true;
        public bool WriteTextFallbackResult { get; set; } = true;
        public TaskCompletionSource<bool>? FallbackCompletion { get; set; }
        public bool WritePngResult { get; set; } = true;
        public bool NeedsUiDispatchFlag { get; set; }
        public Action? OnTryReadFiles { get; set; }

        public bool LastWriteWasCut { get; private set; }
        public string? LastWrittenText { get; private set; }
        public string? LastFallbackText { get; private set; }
        public byte[]? LastWrittenPng { get; private set; }

        public int HasFilesCalls { get; private set; }
        public int HasImageCalls { get; private set; }
        public int TryWriteTextCalls { get; private set; }
        public int TryWriteTextFallbackCalls { get; private set; }
        public int TryWritePngImageCalls { get; private set; }
        public int UiDispatchCalls { get; private set; }

        public bool NeedsUiDispatch => NeedsUiDispatchFlag;

        public Task<T> InvokeOnUiThreadAsync<T>(Func<Task<T>> action)
        {
            UiDispatchCalls++;
            NeedsUiDispatchFlag = false;
            return action();
        }

        public uint GetSequenceNumber() => _sequence;
        public void AdvanceSequence() => _sequence++;

        public void SetExternalFiles(string[] paths, bool isCut)
        {
            _files = paths;
            _isCut = isCut;
            _imagePng = null;
            _sequence++;
        }

        public void SetExternalImage(byte[] png)
        {
            _files = null;
            _isCut = false;
            _imagePng = png;
            _sequence++;
        }

        public void SetExternalText(string text)
        {
            _files = null;
            _isCut = false;
            _imagePng = null;
            LastWrittenText = text;
            _sequence++;
        }

        public bool HasFiles()
        {
            HasFilesCalls++;
            return _files is { Length: > 0 };
        }

        public bool HasImage()
        {
            HasImageCalls++;
            return _imagePng is { Length: > 0 };
        }

        public bool TryWriteFiles(IReadOnlyList<string> paths, bool isCut)
        {
            if (!WriteFilesResult || paths.Count == 0)
                return false;
            _files = [.. paths];
            _isCut = isCut;
            _imagePng = null;
            LastWriteWasCut = isCut;
            _sequence++;
            return true;
        }

        public bool TryWriteText(string text)
        {
            TryWriteTextCalls++;
            if (!WriteTextResult)
                return false;
            _files = null;
            _isCut = false;
            _imagePng = null;
            LastWrittenText = text;
            _sequence++;
            return true;
        }

        public async Task<bool> TryWriteTextFallbackAsync(string text)
        {
            TryWriteTextFallbackCalls++;
            if (!WriteTextFallbackResult)
                return false;
            if (FallbackCompletion != null)
                await FallbackCompletion.Task.ConfigureAwait(false);
            _files = null;
            _isCut = false;
            _imagePng = null;
            LastFallbackText = text;
            _sequence++;
            return true;
        }

        public bool TryWritePngImage(byte[] pngBytes)
        {
            TryWritePngImageCalls++;
            if (!WritePngResult || pngBytes.Length == 0)
                return false;
            _files = null;
            _isCut = false;
            _imagePng = [.. pngBytes];
            LastWrittenPng = [.. pngBytes];
            _sequence++;
            return true;
        }

        public bool TryReadFiles(out string[] paths, out bool isCut)
        {
            OnTryReadFiles?.Invoke();
            if (_files is { Length: > 0 })
            {
                paths = [.. _files];
                isCut = _isCut;
                return true;
            }
            paths = [];
            isCut = false;
            return false;
        }

        public byte[]? TryReadImageAsPng() => _imagePng is { Length: > 0 } ? [.. _imagePng] : null;
    }

    private sealed class FakeDirectoryChangeNotifier : IDirectoryChangeNotifier
    {
        public List<string[]> Notifications { get; } = [];
        public Action<string[]>? OnNotify { get; set; }

        public void NotifyChanged(string[] directoryPaths, FileListViewModel? excludeVm = null)
        {
            Notifications.Add(directoryPaths);
            OnNotify?.Invoke(directoryPaths);
        }

        public void SuppressRefresh(string[] directoryPaths, TimeSpan duration) { }
        public void Subscribe(FileListViewModel vm) { }
        public void Unsubscribe(FileListViewModel vm) { }
    }

    private sealed class FakeFileService(string root) : IFileService
    {
        public List<(string Source, string DestDir, bool Overwrite)> MoveCalls { get; } = [];
        public List<(string Source, string DestDir)> CopyCalls { get; } = [];

        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".Trash");

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public IReadOnlyList<string> GetVolumes() => [root];
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? string.Empty;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;

        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        {
            MoveCalls.Add((sourcePath, destinationDirectory, overwrite));
            var target = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));
            if (!overwrite && (File.Exists(target) || Directory.Exists(target)))
                throw new IOException($"Destination already exists: {target}");
            File.Move(sourcePath, target, overwrite);
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            CopyCalls.Add((sourcePath, destinationDirectory));
            var target = Path.Combine(destinationDirectory, Path.GetFileName(sourcePath));
            if (File.Exists(target))
            {
                var name = Path.GetFileNameWithoutExtension(target);
                var ext = Path.GetExtension(target);
                target = Path.Combine(destinationDirectory, $"{name} (2){ext}");
            }
            File.Copy(sourcePath, target, overwrite: false);
            return Task.CompletedTask;
        }

        public async Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        {
            foreach (var source in sourcePaths)
                await MoveAsync(source, destinationDirectory, overwrite: false);
        }
    }
}
