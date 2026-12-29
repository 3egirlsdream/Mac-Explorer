using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services.Impl;
using Renci.SshNet;

namespace MacExplorer.Services;

public sealed partial class CompositeFileService : IFileService, IBatchTrashFileService
{
    private readonly IFileService _localService;
    private readonly IRemoteFileService _remoteService;
    private readonly IBackgroundTaskManager? _taskManager;
    private readonly IRemoteConnectionService? _connections;
    private readonly Func<IFileOperationHistoryService?>? _history;
    private readonly IRatingService? _ratings;
    private readonly IFileConflictResolver? _conflicts;
    private readonly IFileTagService? _tags;
    private readonly IAiTagService? _analysis;
    private readonly HomeWorkspaceService? _homeWorkspace;
    internal bool HandlesConflicts => _conflicts != null;
    public CompositeFileService(IFileService localService, IRemoteFileService remoteService,
        IBackgroundTaskManager? taskManager = null, IRemoteConnectionService? connections = null,
        Func<IFileOperationHistoryService?>? history = null, IRatingService? ratings = null,
        IFileConflictResolver? conflicts = null, IFileTagService? tags = null, IAiTagService? analysis = null,
        HomeWorkspaceService? homeWorkspace = null)
    { _localService = localService; _remoteService = remoteService; _taskManager = taskManager; _connections = connections; _history = history; _ratings = ratings;
        _conflicts = conflicts; _tags = tags; _analysis = analysis; _homeWorkspace = homeWorkspace; }
    private IFileService Resolve(string? path) => VirtualPath.IsRemotePath(path) ? _remoteService : _localService;
    public string HomeDirectory => _localService.HomeDirectory;
    public string RootDirectory => _localService.RootDirectory;
    public string TrashDirectory => _localService.TrashDirectory;
    public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        => Resolve(path).GetDirectoryContentsAsync(path, cancellationToken);
    public IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(string path, int batchSize = 256, CancellationToken cancellationToken = default)
        => Resolve(path).EnumerateDirectoryBatchesAsync(path, batchSize, cancellationToken);
    public Task<FileSystemEntry?> GetEntryAsync(string path) => Resolve(path).GetEntryAsync(path);
    public Task<bool> ExistsAsync(string path) => Resolve(path).ExistsAsync(path);
    public string GetParentPath(string path) => Resolve(path).GetParentPath(path);
    public string CombinePath(string directory, string name) => Resolve(directory).CombinePath(directory, name);
    public IReadOnlyList<string> GetVolumes() => _localService.GetVolumes();
    public bool IsCrossVolume(string sourcePath, string destinationPath)
        => VirtualPath.IsRemotePath(sourcePath) != VirtualPath.IsRemotePath(destinationPath)
            || !VirtualPath.IsRemotePath(sourcePath) && _localService.IsCrossVolume(sourcePath, destinationPath);
    public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
        => _localService.ResolveAppIconsAsync(entries, onBatchResolved, cancellationToken);

    private Task<T> Run<T>(BackgroundTaskKind kind, string label, IReadOnlyList<string> sources, string? destination,
        Func<FileTaskContext, Task<T>> action, CancellationToken token = default)
        => FileTaskContext.RunAsync(_taskManager, new(kind, LocalizationText.Get(label), sources, destination), action, token);
    private Task<T> RunFileOperation<T>(FileOperationPresentation mode, BackgroundTaskKind kind, string label,
        IReadOnlyList<string> sources, string? destination, Func<FileTaskContext, Task<T>> action, CancellationToken token = default)
        => RunOperationAsync(this, _taskManager, mode, new(kind, LocalizationText.Get(label), sources, destination), action, token);

    internal Task CopyBatchAsync(IReadOnlyList<string> sources, string destination)
        => RunFileOperation(FileOperationPresentation.Copy, BackgroundTaskKind.Copy, "复制文件", sources, destination, async context =>
        {
            foreach (var source in sources) await CopyAsync(source, destination);
            return true;
        });

    internal Task PermanentlyDeleteBatchAsync(IReadOnlyList<string> sources)
        => RunFileOperation(FileOperationPresentation.Delete, BackgroundTaskKind.Delete, "永久删除", sources, null, async context =>
        {
            var deletedLocal = new List<string>(sources.Count);
            var localPending = new List<string>();
            foreach (var path in sources)
            {
                if (VirtualPath.IsRemotePath(path))
                {
                    await context.CheckpointAsync();
                    context.Task.CurrentFile = path;
                    await DeletePermanentlyAsync(path);
                }
                else if (!context.IsDone("delete:" + path))
                {
                    localPending.Add(path);
                }
            }

            if (localPending.Count > 1)
            {
                var results = new System.Collections.Concurrent.ConcurrentDictionary<string, Exception?>(StringComparer.Ordinal);
                Exception? firstError = null;
                try
                {
                    await Parallel.ForEachAsync(localPending,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 8),
                            CancellationToken = context.CancellationToken
                        },
                        async (path, _) =>
                        {
                            await context.CheckpointAsync();
                            try
                            {
                                await _localService.DeletePermanentlyAsync(path).ConfigureAwait(false);
                                results[path] = null;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (Exception ex) { results[path] = ex; }
                        });
                }
                finally
                {
                    foreach (var path in localPending)
                    {
                        if (!results.TryGetValue(path, out var error)) continue;
                        if (error != null)
                        {
                            if (firstError == null)
                            {
                                firstError = error;
                                context.Task.CurrentFile = path;
                            }
                            var itemError = FileOperationErrors.IsPermissionDenied(error)
                                ? FileOperationErrors.AdminPermissionMessage : error.Message;
                            context.ReportItem(path, null, FileTaskItemState.Failed, itemError);
                            continue;
                        }
                        context.MarkDone("delete:" + path);
                        deletedLocal.Add(path);
                        await RecordAsync(h => h.RecordIrreversibleAsync(path, LocalizationText.Get("永久删除不可撤销。")));
                        context.Batch?.Finish(path);
                        context.ReportItem(path, null, FileTaskItemState.Completed);
                    }
                    if (deletedLocal.Count > 0 && _homeWorkspace != null && !FileOperationHistoryService.IsUndoing)
                        await _homeWorkspace.RecordPathsDeletedAsync(deletedLocal).ConfigureAwait(false);
                }
                if (firstError != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstError).Throw();
            }
            else if (localPending.Count == 1)
            {
                var path = localPending[0];
                await context.CheckpointAsync();
                context.Task.CurrentFile = path;
                await context.StepAsync("delete:" + path, async () =>
                {
                    await _localService.DeletePermanentlyAsync(path).ConfigureAwait(false);
                    return true;
                });
                deletedLocal.Add(path);
                await RecordAsync(h => h.RecordIrreversibleAsync(path, LocalizationText.Get("永久删除不可撤销。")));
                context.Batch?.Finish(path);
                context.ReportItem(path, null, FileTaskItemState.Completed);
            }

            if (localPending.Count == 1 && deletedLocal.Count > 0 && _homeWorkspace != null && !FileOperationHistoryService.IsUndoing)
                await _homeWorkspace.RecordPathsDeletedAsync(deletedLocal).ConfigureAwait(false);
            return true;
        });

    private async Task RecordAsync(Func<IFileOperationHistoryService, Task> record)
    {
        if (FileOperationHistoryService.IsUndoing || FileTaskContext.Current?.Task.Kind == BackgroundTaskKind.BatchRename || _history?.Invoke() is not { } history) return;
        try { await record(history); }
        catch (Exception ex) { FileTaskContext.Current?.Warnings.Add(LocalizationText.Get("历史记录更新失败：{0}", ex.Message)); }
    }
    private static async Task SyncMetadataAsync(Func<Task> action)
    { try { await action(); } catch (Exception ex) { FileTaskContext.Current?.Warnings.Add(ex.Message); } }
    private Task NotifyHomeFileModifiedAsync(string? path)
        => !FileOperationHistoryService.IsUndoing && _homeWorkspace != null && !string.IsNullOrWhiteSpace(path)
            ? _homeWorkspace.RecordFileModifiedAsync(path)
            : Task.CompletedTask;
    private Task NotifyHomePathMovedAsync(string? oldPath, string? newPath)
        => !FileOperationHistoryService.IsUndoing && _homeWorkspace != null
            && FileTaskContext.Current?.Task.Kind != BackgroundTaskKind.BatchRename
            ? _homeWorkspace.RecordPathMovedAsync(oldPath, newPath)
            : Task.CompletedTask;
    private Task NotifyHomePathDeletedAsync(string? path)
        => !FileOperationHistoryService.IsUndoing && _homeWorkspace != null && !string.IsNullOrWhiteSpace(path)
            ? _homeWorkspace.RecordPathDeletedAsync(path)
            : Task.CompletedTask;
    public Task<string> CreateFolderAsync(string parentPath, string name)
        => Run(BackgroundTaskKind.Create, "新建文件夹", [], parentPath, async context =>
        {
            var path = await context.StepAsync("mkdir:" + parentPath + "/" + name, () => Resolve(parentPath).CreateFolderAsync(parentPath, name));
            await RecordAsync(h => h.RecordCreatedAsync(path));
            context.ReportItem(path, path, FileTaskItemState.Completed); return path;
        });
    public Task<string> CreateFileAsync(string parentPath, string name) => CreateFileWithContentAsync(parentPath, name, []);
    public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        => Run(BackgroundTaskKind.Create, "新建文件", [], parentPath, async context =>
        {
            var path = await context.StepAsync("create:" + parentPath + "/" + name,
                () => Resolve(parentPath).CreateFileWithContentAsync(parentPath, name, content));
            await RecordAsync(h => h.RecordCreatedAsync(path));
            await NotifyHomeFileModifiedAsync(path);
            context.ReportItem(path, path, FileTaskItemState.Completed); return path;
        });
    public async Task DeleteAsync(string path, bool moveToTrash = true)
    {
        if (moveToTrash) { await TrashWithResultAsync(path); return; }
        await RunFileOperation(FileOperationPresentation.Delete, BackgroundTaskKind.Delete, "永久删除", [path], null, async context =>
        {
            context.Task.CurrentFile = path;
            if (VirtualPath.IsRemotePath(path) && context.Batch?.Sources.GetValueOrDefault(path) is { } root)
                await DeleteInventoryAsync(root, context);
            else
                await context.StepAsync("delete:" + path, async () => { await Resolve(path).DeleteAsync(path, false); return true; });
            await RecordAsync(h => h.RecordIrreversibleAsync(path, LocalizationText.Get("永久删除不可撤销。")));
            await NotifyHomePathDeletedAsync(path);
            context.Batch?.Finish(path);
            context.ReportItem(path, null, FileTaskItemState.Completed); return true;
        });
    }
    private async Task DeleteInventoryAsync(InventoryItem item, FileTaskContext context, bool reportDeletion = true,
        IReadOnlySet<string>? siblingNames = null, string? copiedPath = null)
    {
        var path = item.Entry.FullPath;
        await context.StepAsync("delete:" + path, async () =>
        {
            var current = await PhysicalEntryAsync(path);
            if (current == null)
            {
                if (IsAutoRemovedAppleDoubleSidecar(path, item.Entry, siblingNames))
                {
                    if (reportDeletion) context.ReportItem(path, null, FileTaskItemState.Completed);
                    return true;
                }
                throw new FileNotFoundException(path);
            }
            if (item.Identity != FileIdentitySnapshot.Capture(path, false) || current.IsSymbolicLink != item.Entry.IsSymbolicLink || current.IsDirectory != item.Entry.IsDirectory ||
                !current.IsDirectory && (current.Size != item.Entry.Size || current.LastModified != item.Entry.LastModified))
                throw Changed();
            HashSet<string>? childNames = null;
            if (OperatingSystem.IsMacOS() && !VirtualPath.IsRemotePath(path) && item.Children.Count > 1)
            {
                childNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var child in item.Children) childNames.Add(Path.GetFileName(child.Entry.FullPath));
            }
            if (copiedPath != null && current.IsDirectory && !current.IsSymbolicLink &&
                await PhysicalEntryAsync(copiedPath) is not { IsDirectory: true, IsSymbolicLink: false })
                throw Changed();
            foreach (var child in item.Children)
                await DeleteInventoryAsync(child, context, reportDeletion, childNames,
                    copiedPath == null ? null : CombinePath(copiedPath, Path.GetFileName(child.Entry.FullPath)));
            await context.CheckpointAsync();
            if (copiedPath != null)
            {
                if (!current.IsDirectory || current.IsSymbolicLink)
                {
                    await VerifyCopyAsync(path, copiedPath, context);
                    if (!Matches(new TargetSnapshot(item.Entry, item.Identity), await SnapshotAsync(path))) throw Changed();
                }
                else if (item.Identity != FileIdentitySnapshot.Capture(path, false) ||
                         await PhysicalEntryAsync(copiedPath) is not { IsDirectory: true, IsSymbolicLink: false })
                    throw Changed();
            }
            context.Task.CurrentFile = path;
            if (VirtualPath.IsRemotePath(path))
            {
                var client = Client(path, context);
                var raw = VirtualPath.ParseRemotePath(path).RemotePath;
                if (current.IsDirectory && !current.IsSymbolicLink) await client.DeleteDirectoryAsync(raw, context.CancellationToken);
                else await client.DeleteFileAsync(raw, context.CancellationToken);
            }
            else LocalFileMove.DeleteEntry(path, current.IsDirectory, current.IsSymbolicLink);
            if (reportDeletion) context.ReportItem(path, null, FileTaskItemState.Completed);
            return true;
        });
    }

    private static bool IsAutoRemovedAppleDoubleSidecar(string path, FileSystemEntry entry, IReadOnlySet<string>? siblingNames)
    {
        if (!OperatingSystem.IsMacOS() || VirtualPath.IsRemotePath(path)
            || entry.IsDirectory || entry.IsSymbolicLink || siblingNames == null)
            return false;
        var name = Path.GetFileName(path);
        if (!name.StartsWith("._", StringComparison.Ordinal) || name.Length <= 2) return false;
        var companionName = name[2..];
        if (!siblingNames.Contains(companionName)) return false;
        var parent = Path.GetDirectoryName(path);
        if (string.IsNullOrEmpty(parent)) return false;
        var companionPath = Path.Combine(parent, companionName);
        return !File.Exists(companionPath) && !Directory.Exists(companionPath);
    }

    public Task<IReadOnlyList<BatchTrashResult>> TrashManyAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
        => RunFileOperation(FileOperationPresentation.Trash, BackgroundTaskKind.Delete, "移到废纸篓", paths, null, async context =>
        {
            if (paths.Count == 0) return (IReadOnlyList<BatchTrashResult>)[];
            var localPaths = new List<string>(paths.Count);
            var remotePaths = new List<string>();
            foreach (var p in paths)
            {
                if (VirtualPath.IsRemotePath(p)) remotePaths.Add(p);
                else localPaths.Add(p);
            }

            var allResults = new List<BatchTrashResult>(paths.Count);
            var deletedSources = new List<string>(paths.Count);
            var historyItems = new List<(string OriginalPath, string TrashPath)>(paths.Count);
            string? firstLocalFailedPath = null;
            var hasSkipped = false;
            try
            {
                if (localPaths.Count > 0)
                {
                    var localResults = await FileTrash.MoveManyAsync(_localService, localPaths, context.CancellationToken).ConfigureAwait(false);
                    foreach (var r in localResults)
                    {
                        allResults.Add(r);
                        if (r.Skipped)
                        {
                            hasSkipped = true;
                            continue;
                        }
                        if (string.IsNullOrEmpty(r.Error))
                        {
                            deletedSources.Add(r.SourcePath);
                            historyItems.Add((r.SourcePath, r.TrashPath ?? ""));
                            if (_ratings != null && !string.IsNullOrEmpty(r.TrashPath))
                                await SyncMetadataAsync(() => _ratings.TransferPathAsync(r.SourcePath, r.TrashPath, true));
                            context.Batch?.Finish(r.SourcePath);
                            context.ReportItem(r.SourcePath, r.TrashPath, FileTaskItemState.Completed);
                        }
                        else
                        {
                            firstLocalFailedPath ??= r.SourcePath;
                            var itemError = r.ErrorCode is 13 or 1 && OperatingSystem.IsMacOS()
                                ? FileOperationErrors.AdminPermissionMessage : r.Error;
                            context.ReportItem(r.SourcePath, null, FileTaskItemState.Failed, itemError);
                            context.Warnings.Add(itemError);
                        }
                    }
                    if (firstLocalFailedPath != null)
                        context.Task.CurrentFile = firstLocalFailedPath;
                }

                if (hasSkipped)
                    context.CancellationToken.ThrowIfCancellationRequested();

                foreach (var remotePath in remotePaths)
                {
                    await context.CheckpointAsync();
                    context.Task.CurrentFile = remotePath;
                    try
                    {
                        if (_remoteService is SftpFileService && context.Batch?.Sources.GetValueOrDefault(remotePath) is { } root)
                            await DeleteInventoryAsync(root, context);
                        else
                            await FileTrash.MoveAsync(_remoteService, remotePath);
                        allResults.Add(new BatchTrashResult(remotePath, null, null));
                        deletedSources.Add(remotePath);
                        historyItems.Add((remotePath, ""));
                        context.Batch?.Finish(remotePath);
                        context.ReportItem(remotePath, null, FileTaskItemState.Completed);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        context.ReportItem(remotePath, null, FileTaskItemState.Failed, ex.Message);
                        allResults.Add(new BatchTrashResult(remotePath, null, ex.Message));
                    }
                }

                return (IReadOnlyList<BatchTrashResult>)allResults;
            }
            finally
            {
                if (historyItems.Count > 0)
                    await RecordAsync(h => h.RecordTrashBatchAsync(historyItems));
                if (deletedSources.Count > 0 && _homeWorkspace != null && !FileOperationHistoryService.IsUndoing)
                    await _homeWorkspace.RecordPathsDeletedAsync(deletedSources).ConfigureAwait(false);
            }
        }, cancellationToken);

    public Task<string?> TrashWithResultAsync(string path)
        => RunFileOperation(FileOperationPresentation.Trash, BackgroundTaskKind.Delete, "移到废纸篓", [path], null, async context =>
        {
            context.Task.CurrentFile = path;
            var output = await context.StepAsync("trash:" + path, async () =>
            {
                if (VirtualPath.IsRemotePath(path) && _remoteService is SftpFileService && context.Batch?.Sources.GetValueOrDefault(path) is { } root)
                {
                    await DeleteInventoryAsync(root, context);
                    return null;
                }
                return await FileTrash.MoveAsync(Resolve(path), path);
            });
            if (_ratings != null && output != null)
                await SyncMetadataAsync(() => _ratings.TransferPathAsync(path, output, true));
            await RecordAsync(h => h.RecordTrashAsync(path, output ?? ""));
            await NotifyHomePathDeletedAsync(path);
            context.Batch?.Finish(path); context.ReportItem(path, output, FileTaskItemState.Completed); return output;
        });
    public Task DeletePermanentlyAsync(string path) => DeleteAsync(path, false);
    public bool CanEmptyTrashDirectly => _localService.CanEmptyTrashDirectly;
    public Task EmptyTrashAsync() => RunFileOperation(FileOperationPresentation.EmptyTrash, BackgroundTaskKind.Delete, "清空废纸篓", [TrashDirectory], null,
        async context =>
        {
            await context.CheckpointAsync();
            await _localService.EmptyTrashAsync();
            return true;
        });
    public Task RenameAsync(string path, string newName)
        => Run(BackgroundTaskKind.Rename, "重命名", [path], CombinePath(GetParentPath(path), newName), async context =>
        {
            var output = CombinePath(GetParentPath(path), newName);
            await context.StepAsync("rename:" + path + ":" + output, async () => { await Resolve(path).RenameAsync(path, newName); return true; });
            if (_ratings != null && FileTaskContext.Current?.Task.Kind != BackgroundTaskKind.BatchRename)
                await SyncMetadataAsync(() => _ratings.TransferPathAsync(path, output, true));
            await RecordAsync(h => h.RecordRenameAsync(path, output));
            await NotifyHomePathMovedAsync(path, output);
            context.ReportItem(path, output, FileTaskItemState.Completed); return true;
        });
    public Task CopyAsync(string sourcePath, string destinationDirectory)
        => CopyWithProgressAsync(sourcePath, destinationDirectory);
    public Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        => RunFileOperation(FileOperationPresentation.Copy, BackgroundTaskKind.Copy, "复制文件", [sourcePath], destinationDirectory, async context =>
        {
            if (_conflicts != null && !FileOperationHistoryService.IsUndoing)
                    return await CopyOrMovePlannedAsync(sourcePath, destinationDirectory, false, context, progress);
            var output = await context.StepAsync("copy:" + sourcePath + ":" + destinationDirectory, async () =>
                !VirtualPath.IsRemotePath(sourcePath) && !VirtualPath.IsRemotePath(destinationDirectory)
                    ? await _localService.CopyWithProgressAsync(sourcePath, destinationDirectory, progress, context.CancellationToken)
                    : await TransferAsync(sourcePath, destinationDirectory, context, progress));
            if (_ratings != null) await SyncMetadataAsync(() => _ratings.TransferPathAsync(sourcePath, output, false));
            await RecordAsync(h => h.RecordCreatedAsync(output, true));
            await NotifyHomeFileModifiedAsync(output);
            context.ReportItem(sourcePath, output, FileTaskItemState.Completed); return output;
        }, ct);
    public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        => RunFileOperation(FileOperationPresentation.Move, BackgroundTaskKind.Move, "移动文件", [sourcePath], destinationDirectory, async context =>
        {
            if (_conflicts != null && !FileOperationHistoryService.IsUndoing)
            {
                context.Task.CurrentFile = sourcePath;
                await CopyOrMovePlannedAsync(sourcePath, destinationDirectory, true, context, null);
                return true;
            }
            var output = CombinePath(destinationDirectory, Path.GetFileName(sourcePath));
            var existed = context.Remember("overwrite:" + output, () => ExistsAsync(output).GetAwaiter().GetResult());
            await context.StepAsync("move:" + sourcePath + ":" + output, async () =>
            {
                if (IsCrossVolume(sourcePath, destinationDirectory) || VirtualPath.IsRemotePath(sourcePath) && VirtualPath.IsRemotePath(destinationDirectory)
                    && VirtualPath.ParseRemotePath(sourcePath).ServerId != VirtualPath.ParseRemotePath(destinationDirectory).ServerId)
                {
                    if (existed) throw new IOException(LocalizationText.Get("跨卷移动的目标已存在，请选择其他位置。"));
                    if (context.Batch == null && !VirtualPath.IsRemotePath(sourcePath) && !VirtualPath.IsRemotePath(destinationDirectory))
                    {
                        // Undo has no preflight batch. Use the copy engine's own manifest.
                        await _localService.MoveWithProgressAsync([sourcePath], destinationDirectory, ct: context.CancellationToken);
                        return true;
                    }
                    var copied = await context.StepAsync("move-copy:" + sourcePath, async () =>
                    {
                        if (!VirtualPath.IsRemotePath(sourcePath) && !VirtualPath.IsRemotePath(destinationDirectory))
                            return await _localService.CopyWithProgressAsync(sourcePath, destinationDirectory, null, context.CancellationToken);
                        return await TransferAsync(sourcePath, destinationDirectory, context, null);
                    });
                    if (HasSkippedItems(sourcePath, context))
                        throw new IOException(LocalizationText.Get("来源包含未复制的项目，已保留源文件。"));
                    if (copied != output) throw new IOException(LocalizationText.Get("目标位置发生冲突，请检查已复制的文件。"));
                    await RemoveMoveSourceAsync(sourcePath, context, copied);
                }
                else await Resolve(sourcePath).MoveAsync(sourcePath, destinationDirectory, overwrite);
                return true;
            });
            if (_ratings != null) await SyncMetadataAsync(() => _ratings.TransferPathAsync(sourcePath, output, true));
            await RecordAsync(h => existed ? h.RecordIrreversibleAsync(output, LocalizationText.Get("覆盖操作不可撤销。"))
                : h.RecordMoveAsync(sourcePath, output));
            await NotifyHomePathMovedAsync(sourcePath, output);
            context.ReportItem(sourcePath, output, FileTaskItemState.Completed); return true;
        });
    public async Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
    {
        await RunFileOperation(FileOperationPresentation.Move, BackgroundTaskKind.Move, "移动文件", sourcePaths, destinationDirectory, async context =>
        {
            foreach (var path in sourcePaths) { await context.CheckpointAsync(); await MoveAsync(path, destinationDirectory); }
            progress?.Report(new() { Percentage = 100 }); return true;
        }, ct);
    }

    private SftpClient Client(string path, FileTaskContext context)
    {
        var id = VirtualPath.ParseRemotePath(path).ServerId;
        return context.Resource("sftp:" + id, () => _connections != null
            ? _connections.LeaseClientAsync(id, context.CancellationToken).GetAwaiter().GetResult()
            : throw new InvalidOperationException("Remote connection service unavailable"));
    }
    private Stream Read(string path, FileTaskContext context) => VirtualPath.IsRemotePath(path)
        ? Client(path, context).OpenRead(VirtualPath.ParseRemotePath(path).RemotePath) : File.OpenRead(path);
    private static bool HasSkippedItems(string source, FileTaskContext context)
        => context.Results.Any(item => item.State == FileTaskItemState.Skipped
            && BackgroundTaskManager.IsSameOrChildPath(item.Source, source));

    // File operations need the physical children and any enumeration error.
    // The browser listing can be partial and can include a second Applications directory.
    private async Task<IReadOnlyList<string>> GetOperationChildPathsAsync(string path, CancellationToken token)
    {
        if (VirtualPath.IsRemotePath(path))
        {
            var entries = await _remoteService.GetDirectoryContentsAsync(path, token);
            return entries.Select(entry => entry.FullPath).ToArray();
        }

        DirectoryAccess.Current.EnsureAccess(path);
        return await Task.Run(() =>
        {
            var paths = new List<string>();
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                token.ThrowIfCancellationRequested();
                FileTaskContext.Checkpoint();
                paths.Add(child);
            }
            return paths;
        }, token);
    }

    private async Task RemoveMoveSourceAsync(string source, FileTaskContext context, string copiedPath)
    {
        await context.CheckpointAsync();
        var item = context.Batch?.Sources.GetValueOrDefault(source) ?? throw Changed();
        if (item.Entry.IsDirectory)
        {
            // Delete only the approved inventory on every platform, never the live tree.
            await DeleteInventoryAsync(item, context, reportDeletion: false, copiedPath: copiedPath);
            return;
        }
        await VerifyCopyAsync(source, copiedPath, context);
        if (!Matches(new TargetSnapshot(item.Entry, item.Identity), await SnapshotAsync(source))) throw Changed();
        await Resolve(source).DeleteAsync(source, false);
    }

    private async Task VerifyCopyAsync(string source, string destination, FileTaskContext context)
    {
        var sourceEntry = await PhysicalEntryAsync(source) ?? throw new FileNotFoundException(source);
        var target = await SnapshotAsync(destination);
        var targetEntry = target?.Entry;
        if (targetEntry == null || sourceEntry.IsSymbolicLink != targetEntry.IsSymbolicLink ||
            !sourceEntry.IsSymbolicLink && sourceEntry.IsDirectory != targetEntry.IsDirectory)
            throw Changed();
        if (sourceEntry.IsSymbolicLink)
        {
            if (VirtualPath.IsRemotePath(source) || VirtualPath.IsRemotePath(destination)
                || new FileInfo(source).LinkTarget != new FileInfo(destination).LinkTarget)
                throw new IOException(LocalizationText.Get("复制校验失败，已保留源文件。"));
        }
        else if (sourceEntry.IsDirectory)
        {
            foreach (var child in await GetOperationChildPathsAsync(source, context.CancellationToken))
                await VerifyCopyAsync(child, CombinePath(destination, Path.GetFileName(child)), context);
        }
        else
        {
            if (targetEntry.Size != sourceEntry.Size) throw Changed();
            using var left = Read(source, context);
            using var right = Read(destination, context);
            await LocalFileMove.VerifyContentsAsync(left, right, sourceEntry.Size, context);
            if (!Matches(target, await SnapshotAsync(destination))) throw Changed();
        }
    }
    private async Task<string> TransferAsync(string source, string directory, FileTaskContext context, IProgress<FileOperationProgress>? progress)
    {
        if (!VirtualPath.IsRemotePath(source)) DirectoryAccess.Current.EnsureAccess(source);
        if (!VirtualPath.IsRemotePath(directory)) DirectoryAccess.Current.EnsureAccess(directory);
        return await SftpTransfer.CopyAsync(source, directory, context, path => Client(path, context), progress);
    }
}
