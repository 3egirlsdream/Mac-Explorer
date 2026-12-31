using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Renci.SshNet;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "SafePasteB")]
public sealed class SafePasteBTests : IDisposable
{
    private readonly string _root;
    private readonly DirectoryAccess _directories;
    private readonly IDisposable _directoryScope;

    public SafePasteBTests()
    {
        _root = Directory.CreateDirectory(
            Path.Combine(RuntimePaths.TestRoot ?? Path.GetTempPath(), "fk-awaui-safepaste-" + Guid.NewGuid().ToString("N"))).FullName;
        _directories = new DirectoryAccess(Path.Combine(_root, "access.json"), true, internalRoots: [_root, RuntimePaths.DataDirectory]);
        _directoryScope = DirectoryAccess.UseForTests(_directories);
    }

    public void Dispose()
    {
        _directoryScope.Dispose();
        _directories.Dispose();
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private string At(string relativePath, string content = "data")
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private string Dir(string relativePath)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(path);
        return path;
    }

    private static FileSystemEntry EntryFor(string path)
    {
        var isDir = Directory.Exists(path);
        return new FileSystemEntry
        {
            Name = Path.GetFileName(path.TrimEnd('/', '\\')),
            FullPath = path,
            IsDirectory = isDir
        };
    }

    private sealed class FixedConflictResolver(FileConflictAction action, bool applyToRemaining = false) : IFileConflictResolver
    {
        public int CallCount { get; private set; }

        public Task<FileConflictDecision> ResolveAsync(FileConflict conflict, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            return Task.FromResult(new FileConflictDecision(action, applyToRemaining));
        }
    }

    private sealed class FakeSystemClipboard : IClipboardService
    {
        private ClipboardEntry? _entry;
        private long _changeCount = 1;
        private long _entryChangeCount = -1;
        private string[]? _externalFiles;
        private ClipboardImageData? _externalImage;

        public Task<bool>? PendingFileCopy { get; set; }

        public void CopyFiles(string[] paths)
        {
            _changeCount++;
            _externalFiles = null;
            _externalImage = null;
            _entry = new ClipboardEntry { SourcePaths = paths.ToList(), Operation = ClipboardOperation.Copy };
            _entryChangeCount = _changeCount;
        }

        public void CutFiles(string[] paths, FileTag? sourceTag = null)
        {
            _changeCount++;
            _externalFiles = null;
            _externalImage = null;
            _entry = new ClipboardEntry
            {
                SourcePaths = paths.ToList(),
                Operation = ClipboardOperation.Cut,
                SourceTag = sourceTag
            };
            _entryChangeCount = _changeCount;
        }

        public void SimulateExternalPlainText()
        {
            _changeCount++;
            _externalFiles = null;
            _externalImage = null;
        }

        public void SimulateExternalFiles(params string[] paths)
        {
            _changeCount++;
            _externalFiles = paths;
            _externalImage = null;
        }

        public void SimulateExternalImage(byte[] bytes, string extension = ".png")
        {
            _changeCount++;
            _externalFiles = null;
            _externalImage = new ClipboardImageData(bytes, extension);
        }

        public Task CopyTextAsync(string text)
        {
            SimulateExternalPlainText();
            return Task.CompletedTask;
        }

        public Task PasteFilesAsync(string targetDirectory) => Task.CompletedTask;

        public bool HasClipboardFiles => _entry is { IsEmpty: false };

        public bool HasPasteableContent => PendingFileCopy != null || GetPasteKind() != ClipboardPasteKind.None;

        public ClipboardPasteKind GetPasteKind()
        {
            if (_entry is { IsEmpty: false } && _entryChangeCount == _changeCount)
                return ClipboardPasteKind.InAppFiles;

            // External pasteboard update invalidates stale in-app cut/copy entry (matches MacClipboardService).
            _entry = null;
            _entryChangeCount = -1;

            if (_externalFiles is { Length: > 0 })
                return ClipboardPasteKind.ExternalFiles;
            if (_externalImage != null)
                return ClipboardPasteKind.Image;
            return ClipboardPasteKind.None;
        }

        public bool TryAdoptExternalFiles()
        {
            if (_externalFiles is not { Length: > 0 })
                return false;
            _entry = new ClipboardEntry
            {
                SourcePaths = _externalFiles.ToList(),
                Operation = ClipboardOperation.Copy
            };
            _entryChangeCount = _changeCount;
            return true;
        }

        public ClipboardImageData? ReadExternalImage() => _externalImage;

        public ClipboardEntry? GetClipboardEntry() => _entry;

        public void Clear()
        {
            _entry = null;
            _entryChangeCount = -1;
            _externalFiles = null;
            _externalImage = null;
        }
    }

    private sealed class FakeFileTagService : IFileTagService
    {
        private readonly Dictionary<string, HashSet<string>> _members = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, FileTag> _tags = new(StringComparer.OrdinalIgnoreCase);

        public event EventHandler? TagsChanged;
        public event EventHandler<TagRenamedEventArgs>? TagRenamed { add { } remove { } }

        public int SetTagCalls { get; private set; }
        public int MoveTagCalls { get; private set; }

        public FileTag RegisterTag(string name)
        {
            var tag = new FileTag(name, FileTagCatalog.CustomTagColor, FileTagKind.Custom);
            _tags[name] = tag;
            _members.TryAdd(name, new HashSet<string>(StringComparer.Ordinal));
            return tag;
        }

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default)
            => Task.FromResult(RegisterTag(name));

        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default)
            => Task.FromResult(RegisterTag(name));

        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default)
        {
            _tags.Remove(tag.Name);
            _members.Remove(tag.Name);
            return Task.CompletedTask;
        }

        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default)
        {
            IReadOnlyList<FileTag> result = _members
                .Where(kv => kv.Value.Contains(filePath))
                .Select(kv => _tags.GetValueOrDefault(kv.Key) ?? new FileTag(kv.Key, FileTagCatalog.CustomTagColor, FileTagKind.Custom))
                .ToArray();
            return Task.FromResult(result);
        }

        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default)
        {
            SetTagCalls++;
            if (!_members.TryGetValue(tag.Name, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                _members[tag.Name] = set;
                _tags.TryAdd(tag.Name, tag);
            }
            foreach (var p in filePaths)
            {
                if (applied) set.Add(p);
                else set.Remove(p);
            }
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        }

        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default)
        {
            MoveTagCalls++;
            if (_members.TryGetValue(sourceTag.Name, out var srcSet))
                srcSet.ExceptWith(filePaths);
            if (!_members.TryGetValue(targetTag.Name, out var dstSet))
            {
                dstSet = new HashSet<string>(StringComparer.Ordinal);
                _members[targetTag.Name] = dstSet;
                _tags.TryAdd(targetTag.Name, targetTag);
            }
            dstSet.UnionWith(filePaths);
            TagsChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new TagSyncResult(filePaths.Count, 0));
        }

        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new TagSyncResult(0, 0));

        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileTag>>(_tags.Values.ToArray());

        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(_members.TryGetValue(tag.Name, out var set) ? set.ToArray() : []);

        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default)
        {
            foreach (var set in _members.Values)
            {
                if (set.Remove(oldPath)) set.Add(newPath);
            }
            return Task.CompletedTask;
        }

        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default)
        {
            foreach (var set in _members.Values)
            {
                if (set.Contains(sourcePath)) set.Add(destinationPath);
            }
            return Task.CompletedTask;
        }

        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default)
        {
            foreach (var set in _members.Values) set.Remove(path);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRemoteRecordingFileService : IRemoteFileService
    {
        public List<(string Source, string Destination, bool IsMove)> Operations { get; } = [];
        private readonly HashSet<string> _existing = new(StringComparer.Ordinal);

        public string HomeDirectory => "/";
        public string RootDirectory => "/";
        public string TrashDirectory => "/.Trash";

        public void SetCurrentServer(string serverId) { }
        public SftpClient? GetConnectedClient() => null;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return [];
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult<FileSystemEntry?>(new FileSystemEntry { FullPath = path, Name = Path.GetFileName(path.TrimEnd('/')), IsDirectory = false });

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_existing.Contains(path) || File.Exists(path) || Directory.Exists(path));

        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(CombinePath(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(CombinePath(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;

        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        {
            var dest = CombinePath(destinationDirectory, Path.GetFileName(sourcePath.TrimEnd('/', '\\')));
            Operations.Add((sourcePath, dest, true));
            _existing.Add(dest);
            return Task.CompletedTask;
        }

        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            var dest = CombinePath(destinationDirectory, Path.GetFileName(sourcePath.TrimEnd('/', '\\')));
            Operations.Add((sourcePath, dest, false));
            _existing.Add(dest);
            return Task.CompletedTask;
        }

        public Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var dest = CombinePath(destinationDirectory, Path.GetFileName(sourcePath.TrimEnd('/', '\\')));
            Operations.Add((sourcePath, dest, false));
            _existing.Add(dest);
            return Task.FromResult(dest);
        }

        public string GetParentPath(string path) => path;

        public string CombinePath(string directory, string name)
            => directory.EndsWith('/') ? directory + name : directory + "/" + name;

        public IReadOnlyList<string> GetVolumes() => [];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
            IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TestProductionHost : IAsyncDisposable
    {
        public required ServiceProvider Services { get; init; }
        public required FakeSystemClipboard Clipboard { get; init; }
        public required BackgroundTaskManager Tasks { get; init; }
        public required FileOperationHistoryService History { get; init; }
        public required IFileService FileService { get; init; }
        public required FileListViewModel FileList { get; init; }
        public required FileOperationsCoordinator Coordinator { get; init; }
        public FakeFileTagService? TagService { get; init; }

        public async ValueTask DisposeAsync()
        {
            FileList.Dispose();
            await Tasks.ShutdownAsync();
            Services.Dispose();
        }
    }

    private TestProductionHost CreateProductionHost(
        IFileConflictResolver? conflictResolver = null,
        FakeFileTagService? tagService = null,
        IFileService? customFileService = null, bool browseOnly = false)
    {
        var clipboard = new FakeSystemClipboard();
        var tasks = new BackgroundTaskManager();
        var resolver = conflictResolver ?? new FixedConflictResolver(FileConflictAction.Replace);
        FileOperationHistoryService? history = null;
        IFileService files = customFileService ?? new CompositeFileService(
            new MacFileService(),
            null!,
            tasks,
            history: () => history,
            conflicts: resolver,
            tags: tagService);
        history = new FileOperationHistoryService(files, fileTagService: tagService, tasks: tasks);

        var sc = new ServiceCollection();
        sc.AddSingleton<IClipboardService>(clipboard);
        sc.AddSingleton<IBackgroundTaskManager>(tasks);
        sc.AddSingleton<IFileService>(files);
        sc.AddSingleton<IFileOperationHistoryService>(history);
        sc.AddSingleton(resolver);
        if (tagService != null)
            sc.AddSingleton<IFileTagService>(tagService);
        var sp = sc.BuildServiceProvider();

        var nav = new NavigationViewModel(files);
        var fileOpsVm = new FileOpsViewModel(clipboard, files, tasks,
            fileOperationHistoryService: history, fileTagService: tagService);
        var fl = new FileListViewModel(
            nav,
            fileOpsVm,
            new SearchViewModel(),
            new ArchiveViewModel(taskManager: tasks),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            files,
            clipboardService: clipboard,
            fileTagService: tagService,
            conversionTaskManager: tasks) { IsBrowseOnly = browseOnly };

        var coordinator = new FileOperationsCoordinator(sp, () => fl);
        return new TestProductionHost
        {
            Services = sp,
            Clipboard = clipboard,
            Tasks = tasks,
            History = history,
            FileService = files,
            FileList = fl,
            Coordinator = coordinator,
            TagService = tagService
        };
    }

    // ── 1. Production Path: Reuse real FileListViewModel / CompositeFileService / Queue / History ──

    [Fact]
    public async Task BrowseOnlyPaste_DoesNotFallBackToLocalWrites()
    {
        var source = At("src/read-only.txt", "source");
        var dir = Path.GetDirectoryName(At("dest/keep.txt", "untouched"))!;
        await using var host = CreateProductionHost(browseOnly: true);
        await host.FileList.NavigateToAsync(dir);
        await host.Coordinator.CopySelectedAsync([EntryFor(source)]);
        Assert.Empty(await host.Coordinator.PasteAsync(dir));
        Assert.False(File.Exists(Path.Combine(dir, "read-only.txt")));
        Assert.Empty(host.History.Records);
    }

    [Fact]
    public async Task PendingCopy_WhenLocationChanges_DoesNotWriteToEitherLocation()
    {
        var source = At("src/pending.txt", "source");
        var first = Path.GetDirectoryName(At("first/keep.txt", "first"))!;
        var second = Path.GetDirectoryName(At("second/keep.txt", "second"))!;
        await using var host = CreateProductionHost();
        await host.FileList.NavigateToAsync(first);
        await host.Coordinator.CopySelectedAsync([EntryFor(source)]);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Clipboard.PendingFileCopy = ready.Task;
        var paste = host.Coordinator.PasteAsync(first);
        await host.FileList.NavigateToAsync(second);
        host.Clipboard.PendingFileCopy = null;
        ready.SetResult(true);
        Assert.Empty(await paste);
        Assert.False(File.Exists(Path.Combine(first, "pending.txt")));
        Assert.False(File.Exists(Path.Combine(second, "pending.txt")));
    }

    [Fact]
    public async Task ProductionPaste_ReusesCompositeAndHistory_SafeReplaceAndSingleNonRepeatingUndo()
    {
        var source = At("src/report.txt", "new-version");
        var target = At("dest/report.txt", "old-version");
        var destDir = Path.GetDirectoryName(target)!;

        await using var host = CreateProductionHost(new FixedConflictResolver(FileConflictAction.Replace));
        await host.FileList.NavigateToAsync(destDir);

        Assert.Equal(1, await host.Coordinator.CopySelectedAsync([EntryFor(source)]));
        var pasted = await host.Coordinator.PasteAsync(destDir);

        Assert.Contains(target, pasted);
        Assert.Equal("new-version", File.ReadAllText(target));
        Assert.Equal("new-version", File.ReadAllText(source));
        Assert.Single(host.History.Records);
        Assert.Equal(FileOperationKind.Replace, host.History.Records[0].Kind);
        Assert.NotEmpty(host.Tasks.Tasks);
        Assert.True(host.Coordinator.CanUndo);

        // First undo restores old version and cleans up replacement backup.
        Assert.True(await host.Coordinator.UndoLastAsync());
        Assert.Equal("old-version", File.ReadAllText(target));
        Assert.Equal("new-version", File.ReadAllText(source));
        Assert.Empty(Directory.GetDirectories(destDir, ".MacExplorer-replace*"));
        Assert.False(host.Coordinator.CanUndo);

        // Consecutive second undo must NOT repeat or fail destructively.
        Assert.False(await host.Coordinator.UndoLastAsync());
        Assert.Equal("old-version", File.ReadAllText(target));
    }

    [Fact]
    public async Task ProductionPaste_ColumnViewActiveOperationDirectory_PastesIntoActiveColumn()
    {
        var rootDir = Dir("colroot");
        var childDir = Dir("colroot/child");
        var srcFile = At("external/note.txt", "column-data");

        await using var host = CreateProductionHost();
        await host.FileList.NavigateToAsync(rootDir);
        host.FileList.SetViewMode(ViewMode.Column);
        host.FileList.EnsureRootColumnInitialized();

        var childEntry = host.FileList.GetEntriesForColumn(0).First(e => string.Equals(e.FullPath, childDir, StringComparison.Ordinal));
        await host.FileList.OpenColumnForFolderAsync(0, childEntry);
        host.FileList.FocusColumn(1, trimRight: false, clearSelection: true);

        Assert.Equal(childDir, host.FileList.ActiveOperationDirectory);
        Assert.Equal(rootDir, host.FileList.CurrentPath);

        await host.Coordinator.CutSelectedAsync([EntryFor(srcFile)]);
        var pasted = await host.Coordinator.PasteAsync(host.FileList.ActiveOperationDirectory);

        var expected = Path.Combine(childDir, "note.txt");
        Assert.Contains(expected, pasted);
        Assert.True(File.Exists(expected));
        Assert.False(File.Exists(srcFile));
        Assert.False(File.Exists(Path.Combine(rootDir, "note.txt")));

        // Undo moves back to srcFile cleanly (never touches user Trash) and does not repeat.
        Assert.True(await host.Coordinator.UndoLastAsync());
        Assert.False(File.Exists(expected));
        Assert.Equal("column-data", File.ReadAllText(srcFile));
        Assert.False(await host.Coordinator.UndoLastAsync());
    }

    [Fact]
    public async Task ProductionPaste_ExternalFilesAndClipboardImage_AdoptSystemClipboardWithoutStaleInternalHijack()
    {
        var staleFile = At("src/stale.txt", "stale");
        var externalFile = At("src/external.txt", "from-finder");
        var destDir = Dir("dest");

        await using var host = CreateProductionHost();
        await host.FileList.NavigateToAsync(destDir);

        // 1. Copy stale file in-app, then simulate Finder copying externalFile onto system pasteboard.
        await host.Coordinator.CopySelectedAsync([EntryFor(staleFile)]);
        host.Clipboard.SimulateExternalFiles(externalFile);

        Assert.True(host.Coordinator.HasClipboardItems());
        var pastedFiles = await host.Coordinator.PasteAsync(destDir);

        Assert.Contains(Path.Combine(destDir, "external.txt"), pastedFiles);
        Assert.True(File.Exists(Path.Combine(destDir, "external.txt")));
        Assert.False(File.Exists(Path.Combine(destDir, "stale.txt")));

        // 2. Simulate screenshot image on system pasteboard -> writes image file into destination.
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        host.Clipboard.SimulateExternalImage(fakePng, ".png");

        Assert.True(host.Coordinator.HasClipboardItems());
        var beforePngs = Directory.GetFiles(destDir, "*.png");
        await host.Coordinator.PasteAsync(destDir);
        var afterPngs = Directory.GetFiles(destDir, "*.png");

        var createdPng = Assert.Single(afterPngs.Except(beforePngs));
        Assert.Equal(fakePng, File.ReadAllBytes(createdPng));
    }

    [Fact]
    public async Task ProductionPaste_ColumnViewImagePaste_WritesToActiveNonRootColumn()
    {
        var rootDir = Dir("imgcol");
        var childDir = Dir("imgcol/sub");

        await using var host = CreateProductionHost();
        await host.FileList.NavigateToAsync(rootDir);
        host.FileList.SetViewMode(ViewMode.Column);
        host.FileList.EnsureRootColumnInitialized();
        var childEntry = host.FileList.GetEntriesForColumn(0).First(e => string.Equals(e.FullPath, childDir, StringComparison.Ordinal));
        await host.FileList.OpenColumnForFolderAsync(0, childEntry);
        host.FileList.FocusColumn(1, trimRight: false, clearSelection: true);

        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 8, 7];
        host.Clipboard.SimulateExternalImage(fakePng, ".png");

        var pasted = await host.Coordinator.PasteAsync(host.FileList.ActiveOperationDirectory);

        var created = Assert.Single(pasted);
        Assert.Equal(childDir, Path.GetDirectoryName(created));
        Assert.Equal(fakePng, File.ReadAllBytes(created));
        Assert.Empty(Directory.GetFiles(rootDir, "*.png"));
    }

    [Fact]
    public async Task ProductionPaste_TagView_CopiesAndMovesTagMembership()
    {
        var fileA = At("files/a.txt", "a");
        var fileB = At("files/b.txt", "b");
        var tagSvc = new FakeFileTagService();
        var tagSource = tagSvc.RegisterTag("Inbox");
        var tagTarget = tagSvc.RegisterTag("Done");
        await tagSvc.SetTagAsync([fileB], tagSource, true);

        await using var host = CreateProductionHost(tagService: tagSvc);

        // Copy fileA and paste into tagTarget via Tag virtual path.
        await host.FileList.NavigateToTagAsync(tagTarget);
        await host.Coordinator.CopySelectedAsync([EntryFor(fileA)]);
        await host.Coordinator.PasteAsync(tagTarget.VirtualPath);

        Assert.Contains(fileA, await tagSvc.FindFilePathsAsync(tagTarget));
        Assert.True(tagSvc.SetTagCalls >= 1);

        // Cut fileB while viewing tagSource, then paste into tagTarget -> moves tag membership.
        await host.FileList.NavigateToTagAsync(tagSource);
        await host.Coordinator.CutSelectedAsync([EntryFor(fileB)]);
        await host.FileList.NavigateToTagAsync(tagTarget);
        await host.Coordinator.PasteAsync(tagTarget.VirtualPath);

        Assert.Equal(1, tagSvc.MoveTagCalls);
        Assert.DoesNotContain(fileB, await tagSvc.FindFilePathsAsync(tagSource));
        Assert.Contains(fileB, await tagSvc.FindFilePathsAsync(tagTarget));
        Assert.False(host.Coordinator.IsCutOperation);
    }

    [Fact]
    public async Task ProductionPaste_RemoteTarget_RoutesThroughFileServiceWithoutLocalDirectoryReject()
    {
        var localSrc = At("local/upload.txt", "payload");
        var remoteSvc = new FakeRemoteRecordingFileService();
        const string remoteDest = "__remote:srv1:/uploads";

        await using var host = CreateProductionHost(customFileService: remoteSvc);
        await host.Coordinator.CopySelectedAsync([EntryFor(localSrc)]);

        var pasted = await host.Coordinator.PasteAsync(remoteDest);

        Assert.Contains($"{remoteDest}/upload.txt", pasted);
        var op = Assert.Single(remoteSvc.Operations);
        Assert.Equal(localSrc, op.Source);
        Assert.Equal($"{remoteDest}/upload.txt", op.Destination);
        Assert.False(op.IsMove);
    }

    [Fact]
    public async Task ProductionPaste_ZipTarget_DoesNotRejectAsMissingLocalDirectoryAndSupportsPendingCopy()
    {
        var zipPath = Path.Combine(_root, "sample.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = archive.CreateEntry("existing.txt");
            using var w = new StreamWriter(e.Open());
            w.Write("original");
        }
        var incoming = At("incoming/added.txt", "from-paste");
        var archiveVirtualPath = ArchivePathHelper.Build(zipPath, string.Empty);

        await using var host = CreateProductionHost();
        var pendingTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Clipboard.PendingFileCopy = pendingTcs.Task;

        var pasteTask = host.Coordinator.PasteAsync(archiveVirtualPath);
        host.Clipboard.CopyFiles([incoming]);
        host.Clipboard.PendingFileCopy = null;
        pendingTcs.SetResult(true);

        var result = await pasteTask;

        if (ZipMutationService.Probe(zipPath) != null)
        {
            Assert.NotEmpty(result);
            using var verify = ZipFile.OpenRead(zipPath);
            Assert.NotNull(verify.GetEntry("added.txt"));
        }
    }

    // ── 2. Safe Local Fallback: Atomic Replacement, Rollback, Recursive Preflight, Merge, Cancel, Undo ──

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFallback_ReplacePublishFailure_RollsBackOldTargetAndPreservesSource(bool isCut)
    {
        var source = At("src/doc.txt", "new-data");
        var target = At("dest/doc.txt", "old-precious-data");
        var destDir = Path.GetDirectoryName(target)!;

        var coord = new FileOperationsCoordinator(services: null, () => null!)
        {
            BeforeLocalPublishHookForTests = (_, _) => new IOException("simulated disk failure during publish")
        };

        if (isCut) await coord.CutSelectedAsync([EntryFor(source)]);
        else await coord.CopySelectedAsync([EntryFor(source)]);

        var pasted = await coord.PasteAsync(
            destDir,
            conflictResolver: (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));

        Assert.Empty(pasted);
        Assert.Equal("old-precious-data", File.ReadAllText(target));
        Assert.Equal("new-data", File.ReadAllText(source));
        Assert.Empty(Directory.GetDirectories(destDir, ".MacExplorer-replace*"));
        Assert.False(coord.CanUndo);
        if (isCut)
            Assert.True(coord.IsCutOperation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFallback_ReplaceSuccess_UndoRestoresOldTargetAndDoesNotRepeat(bool isCut)
    {
        var source = At("src/report.txt", "new");
        var target = At("dest/report.txt", "old");
        var destDir = Path.GetDirectoryName(target)!;

        var coord = new FileOperationsCoordinator(services: null, () => null!);
        if (isCut) await coord.CutSelectedAsync([EntryFor(source)]);
        else await coord.CopySelectedAsync([EntryFor(source)]);

        var pasted = await coord.PasteAsync(
            destDir,
            conflictResolver: (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));

        Assert.Equal(new[] { target }, pasted);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(!isCut, File.Exists(source));
        Assert.True(coord.CanUndo);

        // First undo restores old target (and original source for move) and cleans up backup dir.
        Assert.True(await coord.UndoLastAsync());
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(source));
        Assert.Empty(Directory.GetDirectories(destDir, ".MacExplorer-replace*"));
        Assert.False(coord.CanUndo);

        // Second undo must be a no-op.
        Assert.False(await coord.UndoLastAsync());
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal("new", File.ReadAllText(source));
    }

    [Fact]
    public async Task LocalFallback_ReplaceUndo_RejectsPostReplaceEditAndPreservesBothVersions()
    {
        var source = At("src/file.txt", "new");
        var target = At("dest/file.txt", "old");
        var destDir = Path.GetDirectoryName(target)!;

        var coord = new FileOperationsCoordinator(services: null, () => null!);
        await coord.CopySelectedAsync([EntryFor(source)]);
        await coord.PasteAsync(destDir, (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));

        File.WriteAllText(target, "user-edited-after-replace");

        Assert.False(await coord.UndoLastAsync());
        Assert.Equal("user-edited-after-replace", File.ReadAllText(target));
        var backupDir = Assert.Single(Directory.GetDirectories(destDir, ".MacExplorer-replace*"));
        Assert.Equal("old", File.ReadAllText(Path.Combine(backupDir, "previous", "file.txt")));

        // Subsequent undo also returns false without touching edited target or backup.
        Assert.False(await coord.UndoLastAsync());
        Assert.Equal("user-edited-after-replace", File.ReadAllText(target));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LocalFallback_MovingFolderOverFile_RechecksChildrenAfterPublication(bool newChild)
    {
        var child = At("source/docs/memo", "A");
        var sourceDir = Path.GetDirectoryName(child)!;
        var stamp = File.GetLastWriteTimeUtc(child);
        var target = At("destination/docs", "old");
        var destParent = Path.GetDirectoryName(target)!;

        var mutated = false;
        var coord = new FileOperationsCoordinator(services: null, () => null!)
        {
            AfterReplacementPublishedBeforeSourceDeleteHookForTests = (_, _) =>
            {
                if (mutated) return;
                mutated = true;
                if (newChild)
                {
                    At("source/docs/new", "late");
                }
                else
                {
                    File.WriteAllText(child, "B");
                    File.SetLastWriteTimeUtc(child, stamp);
                }
            }
        };

        await coord.CutSelectedAsync([EntryFor(sourceDir)]);
        await coord.PasteAsync(destParent, (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));

        Assert.True(mutated);
        Assert.Equal("A", File.ReadAllText(Path.Combine(target, "memo")));
        Assert.True(coord.CanUndo);

        // Undo restores the original file "old" while preserving the late/modified source intact.
        Assert.True(await coord.UndoLastAsync());
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal(newChild ? "A" : "B", File.ReadAllText(child));
        if (newChild)
            Assert.Equal("late", File.ReadAllText(Path.Combine(sourceDir, "new")));

        Assert.False(await coord.UndoLastAsync());
    }

    [Fact]
    public async Task LocalFallback_InterruptedSourceCleanup_CannotUndoAwayTheOnlyRemainingCopy()
    {
        var child = At("source/docs/memo", "only copy");
        var sourceDir = Path.GetDirectoryName(child)!;
        var target = At("destination/docs", "old");
        var destParent = Path.GetDirectoryName(target)!;

        string? added = null;
        var coord = new FileOperationsCoordinator(services: null, () => null!)
        {
            BeforeDeleteSourceEntryHookForTests = path =>
            {
                if (added == null && string.Equals(path, sourceDir, StringComparison.Ordinal) && !File.Exists(child))
                    added = At("source/docs/new", "late");
            }
        };

        await coord.CutSelectedAsync([EntryFor(sourceDir)]);
        await coord.PasteAsync(destParent, (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));

        Assert.NotNull(added);
        Assert.False(File.Exists(child));
        Assert.False(await coord.UndoLastAsync());
        Assert.Equal("late", File.ReadAllText(added!));
        Assert.Equal("only copy", File.ReadAllText(Path.Combine(target, "memo")));
        var backupDir = Assert.Single(Directory.GetDirectories(destParent, ".MacExplorer-replace*"));
        Assert.Equal("old", File.ReadAllText(Path.Combine(backupDir, "previous", "docs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalFallback_DirectoryMerge_PreservesDestinationOnlyFiles_SharesChoice_AndUndoesCleanly(bool isCut)
    {
        var srcFolder = Path.GetDirectoryName(At("src/folder/a.txt", "new a"))!;
        At("src/folder/b.txt", "new b");
        At("src/folder/nested/c.txt", "new c");

        var dstFolder = Path.GetDirectoryName(At("dest/folder/a.txt", "old a"))!;
        At("dest/folder/b.txt", "old b");
        At("dest/folder/keep.txt", "keep");
        At("dest/folder/nested/c.txt", "old c");
        At("dest/folder/nested/keep2.txt", "keep2");
        var destParent = Path.GetDirectoryName(dstFolder)!;

        var prompts = 0;
        var coord = new FileOperationsCoordinator(services: null, () => null!);
        if (isCut) await coord.CutSelectedAsync([EntryFor(srcFolder)]);
        else await coord.CopySelectedAsync([EntryFor(srcFolder)]);

        await coord.PasteAsync(destParent, (_, _) =>
        {
            prompts++;
            return Task.FromResult(new FileConflictDecision(FileConflictAction.Replace, ApplyToRemaining: true));
        });

        Assert.Equal(1, prompts);
        Assert.Equal("new a", File.ReadAllText(Path.Combine(dstFolder, "a.txt")));
        Assert.Equal("new b", File.ReadAllText(Path.Combine(dstFolder, "b.txt")));
        Assert.Equal("new c", File.ReadAllText(Path.Combine(dstFolder, "nested", "c.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dstFolder, "keep.txt")));
        Assert.Equal("keep2", File.ReadAllText(Path.Combine(dstFolder, "nested", "keep2.txt")));
        Assert.Equal(!isCut, Directory.Exists(srcFolder));

        // Undo restores all overwritten children, preserves destination-only files, and recreates moved source tree.
        Assert.True(await coord.UndoLastAsync());
        Assert.Equal("old a", File.ReadAllText(Path.Combine(dstFolder, "a.txt")));
        Assert.Equal("old b", File.ReadAllText(Path.Combine(dstFolder, "b.txt")));
        Assert.Equal("old c", File.ReadAllText(Path.Combine(dstFolder, "nested", "c.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dstFolder, "keep.txt")));
        Assert.Equal("keep2", File.ReadAllText(Path.Combine(dstFolder, "nested", "keep2.txt")));
        Assert.Equal("new a", File.ReadAllText(Path.Combine(srcFolder, "a.txt")));
        Assert.Equal("new c", File.ReadAllText(Path.Combine(srcFolder, "nested", "c.txt")));

        Assert.False(await coord.UndoLastAsync());
    }

    [Fact]
    public async Task LocalFallback_MoveDirectoryMerge_WithSkippedChild_KeepsSourceFolderAndSkippedChild()
    {
        var srcFolder = Path.GetDirectoryName(At("src/folder/a.txt", "new a"))!;
        At("src/folder/b.txt", "new b");

        var dstFolder = Path.GetDirectoryName(At("dest/folder/a.txt", "old a"))!;
        At("dest/folder/keep.txt", "keep");
        var destParent = Path.GetDirectoryName(dstFolder)!;

        var coord = new FileOperationsCoordinator(services: null, () => null!);
        await coord.CutSelectedAsync([EntryFor(srcFolder)]);

        await coord.PasteAsync(destParent, (conflict, _) =>
        {
            var action = conflict.Source.IsDirectory ? FileConflictAction.Replace : FileConflictAction.Skip;
            return Task.FromResult(new FileConflictDecision(action, ApplyToRemaining: false));
        });

        Assert.Equal("old a", File.ReadAllText(Path.Combine(dstFolder, "a.txt")));
        Assert.Equal("new b", File.ReadAllText(Path.Combine(dstFolder, "b.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dstFolder, "keep.txt")));
        Assert.True(Directory.Exists(srcFolder));
        Assert.Equal("new a", File.ReadAllText(Path.Combine(srcFolder, "a.txt")));
        Assert.False(File.Exists(Path.Combine(srcFolder, "b.txt")));

        // Undo moves b.txt back without harming skipped a.txt or destination keep.txt.
        Assert.True(await coord.UndoLastAsync());
        Assert.Equal("new b", File.ReadAllText(Path.Combine(srcFolder, "b.txt")));
        Assert.Equal("new a", File.ReadAllText(Path.Combine(srcFolder, "a.txt")));
        Assert.Equal("old a", File.ReadAllText(Path.Combine(dstFolder, "a.txt")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(dstFolder, "keep.txt")));
        Assert.False(await coord.UndoLastAsync());
    }

    [Fact]
    public async Task LocalFallback_CancelDuringPreflightConflictResolution_CancelsWholeBatchWithZeroMutations()
    {
        var srcA = At("src/a.txt", "from-a");
        var srcB = At("src/b.txt", "from-b");
        var dstB = At("dest/b.txt", "old-b");
        var destDir = Path.GetDirectoryName(dstB)!;

        using var cts = new CancellationTokenSource();
        var coord = new FileOperationsCoordinator(services: null, () => null!);
        await coord.CopySelectedAsync([EntryFor(srcA), EntryFor(srcB)]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coord.PasteAsync(destDir, (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new FileConflictDecision(FileConflictAction.Replace));
            }, cts.Token));

        // Because preflight resolves all conflicts before mutating disk, even non-conflicting a.txt is untouched.
        Assert.False(File.Exists(Path.Combine(destDir, "a.txt")));
        Assert.Equal("old-b", File.ReadAllText(dstB));
        Assert.False(coord.CanUndo);
    }

    [Fact]
    public async Task LocalFallback_TypeMismatch_DoesNotBlindlyReuseApplyToRemainingReplace()
    {
        var srcFile = At("src/a.txt", "new-a");
        var srcBoxFile = At("src/box", "file-named-box");
        var dstFile = At("dest/a.txt", "old-a");
        var dstBoxChild = At("dest/box/inside.txt", "precious-folder-child");
        var destDir = Path.GetDirectoryName(dstFile)!;

        var prompts = 0;
        var coord = new FileOperationsCoordinator(services: null, () => null!);
        await coord.CopySelectedAsync([EntryFor(srcFile), EntryFor(srcBoxFile)]);

        await coord.PasteAsync(destDir, (conflict, _) =>
        {
            prompts++;
            return conflict.Source.Name == "a.txt"
                ? Task.FromResult(new FileConflictDecision(FileConflictAction.Replace, ApplyToRemaining: true))
                : Task.FromResult(new FileConflictDecision(FileConflictAction.Skip, ApplyToRemaining: false));
        });

        Assert.Equal(2, prompts);
        Assert.Equal("new-a", File.ReadAllText(dstFile));
        Assert.Equal("precious-folder-child", File.ReadAllText(dstBoxChild));
    }

    [Fact]
    public async Task CopyAndCut_RespectSystemClipboardInvalidationAndAdoptNewExternalContent()
    {
        var fileA = At("src/a.txt", "A");
        var fileB = At("src/b.txt", "B");
        var destDir = Dir("dest");

        var clipboard = new FakeSystemClipboard();
        var sc = new ServiceCollection();
        sc.AddSingleton<IClipboardService>(clipboard);
        using var sp = sc.BuildServiceProvider();

        var coord = new FileOperationsCoordinator(sp, () => null!);
        await coord.CopySelectedAsync([EntryFor(fileA)]);
        Assert.True(coord.HasClipboardItems());
        Assert.Equal(new[] { fileA }, coord.ClipboardPaths);

        // External app puts plain text on system pasteboard -> stale fileA must NOT be pasted.
        clipboard.SimulateExternalPlainText();
        Assert.False(coord.HasClipboardItems());
        var afterText = await coord.PasteAsync(destDir);
        Assert.Empty(afterText);
        Assert.False(File.Exists(Path.Combine(destDir, "a.txt")));

        // External app copies fileB -> paste adopts and copies fileB.
        clipboard.SimulateExternalFiles(fileB);
        Assert.True(coord.HasClipboardItems());
        var afterExternal = await coord.PasteAsync(destDir);
        Assert.Equal(new[] { Path.Combine(destDir, "b.txt") }, afterExternal);
        Assert.Equal("B", File.ReadAllText(Path.Combine(destDir, "b.txt")));
    }

    [Fact]
    public async Task LocalFallback_CancelMidBatch_StopsRemainingItemsAndPreservesCompletedUndo()
    {
        var src1 = At("src/first.txt", "first");
        var src2 = At("src/second.txt", "second");
        var src3 = At("src/third.txt", "third");
        var destDir = Dir("dest");

        using var cts = new CancellationTokenSource();
        var coord = new FileOperationsCoordinator(services: null, () => null!)
        {
            BeforeLocalPublishHookForTests = (_, target) =>
            {
                if (Path.GetFileName(target) == "second.txt")
                {
                    cts.Cancel();
                    cts.Token.ThrowIfCancellationRequested();
                }
                return null;
            }
        };

        await coord.CopySelectedAsync([EntryFor(src1), EntryFor(src2), EntryFor(src3)]);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            coord.PasteAsync(destDir, conflictResolver: null, ct: cts.Token));

        Assert.True(File.Exists(Path.Combine(destDir, "first.txt")));
        Assert.False(File.Exists(Path.Combine(destDir, "second.txt")));
        Assert.False(File.Exists(Path.Combine(destDir, "third.txt")));
        Assert.Empty(Directory.GetDirectories(destDir, ".MacExplorer-paste*"));

        // Already-completed first.txt can still be undone cleanly once.
        Assert.True(coord.CanUndo);
        Assert.True(await coord.UndoLastAsync());
        Assert.False(File.Exists(Path.Combine(destDir, "first.txt")));
        Assert.False(await coord.UndoLastAsync());
    }

    [Fact]
    public async Task LocalFallback_PasteFolderIntoSelfOrDescendant_BlockedWithoutMutation()
    {
        var child = At("tree/sub/file.txt", "hello");
        var treeDir = Path.GetDirectoryName(Path.GetDirectoryName(child)!)!;
        var subDir = Path.GetDirectoryName(child)!;

        var coord = new FileOperationsCoordinator(services: null, () => null!);
        await coord.CopySelectedAsync([EntryFor(treeDir)]);

        var pasted = await coord.PasteAsync(subDir);

        Assert.Empty(pasted);
        Assert.False(Directory.Exists(Path.Combine(subDir, "tree")));
        Assert.Equal("hello", File.ReadAllText(child));
        Assert.False(coord.CanUndo);
    }

    [Fact]
    public async Task MixedProductionAndCustomFallback_ConsecutiveUndosFollowExactOrderAndNeverRepeat()
    {
        var src1 = At("src/one.txt", "1");
        var src2 = At("src/two.txt", "2");
        var target2 = At("dest/two.txt", "old-2");
        var destDir = Path.GetDirectoryName(target2)!;

        await using var host = CreateProductionHost();
        await host.FileList.NavigateToAsync(destDir);

        // Step 1: Production path move (records in IFileOperationHistoryService only; undo moves back without Trash).
        await host.Coordinator.CutSelectedAsync([EntryFor(src1)]);
        await host.Coordinator.PasteAsync(destDir);
        Assert.True(File.Exists(Path.Combine(destDir, "one.txt")));
        Assert.False(File.Exists(src1));

        // Step 2: Custom conflictResolver path (records in coordinator local undo stack only).
        await host.Coordinator.CopySelectedAsync([EntryFor(src2)]);
        await host.Coordinator.PasteAsync(
            destDir,
            conflictResolver: (_, _) => Task.FromResult(new FileConflictDecision(FileConflictAction.Replace)));
        Assert.Equal("2", File.ReadAllText(target2));

        // 1st Undo reverses Step 2 ONLY.
        Assert.True(await host.Coordinator.UndoLastAsync());
        Assert.Equal("old-2", File.ReadAllText(target2));
        Assert.True(File.Exists(Path.Combine(destDir, "one.txt")));

        // 2nd Undo reverses Step 1 ONLY.
        Assert.True(await host.Coordinator.UndoLastAsync());
        Assert.False(File.Exists(Path.Combine(destDir, "one.txt")));
        Assert.Equal("1", File.ReadAllText(src1));
        Assert.Equal("old-2", File.ReadAllText(target2));

        // 3rd Undo returns false and repeats NOTHING.
        Assert.False(await host.Coordinator.UndoLastAsync());
        Assert.False(File.Exists(Path.Combine(destDir, "one.txt")));
        Assert.Equal("1", File.ReadAllText(src1));
        Assert.Equal("old-2", File.ReadAllText(target2));
    }
}
