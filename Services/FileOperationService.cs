using MacExplorer.Models;
using MacExplorer.ViewModels;
using Microsoft.Extensions.Logging;
using System.Runtime.ExceptionServices;

namespace MacExplorer.Services;

public sealed record FileOperationResult(IReadOnlyList<string> CompletedPaths,
    IReadOnlyList<string> FailedPaths, IReadOnlyList<string> Warnings,
    IReadOnlyList<string>? NotAttemptedPaths = null);

public sealed class FileOperationPartialException(FileOperationResult result, Exception inner)
    : IOException($"操作未完整完成：已完成 {result.CompletedPaths.Count} 项，失败 {result.FailedPaths.Count} 项。{inner.Message}", inner)
{
    public FileOperationResult Result { get; } = result;
}

/// <summary>One complete move/delete operation, including app metadata and refresh notifications.</summary>
public sealed class FileOperationService(
    IFileService files, IDirectoryChangeNotifier? changes,
    IAiTagService? analysis, IFileTagService? tags,
    IFileOperationHistoryService? history, IBackgroundTaskManager? tasks,
    ILogger? logger)
{
    public async Task<IReadOnlyList<string>> CopyAsync(
        IReadOnlyList<string> sourcePaths, string destinationDirectory)
    {
        try { return (await CopyDetailedAsync(sourcePaths, destinationDirectory)).CompletedPaths; }
        catch (FileOperationPartialException ex)
        {
            ExceptionDispatchInfo.Capture(ex.InnerException!).Throw();
            throw;
        }
    }

    public Task<FileOperationResult> CopyDetailedAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory)
    {
        var paths = sourcePaths.ToArray();
        return CompositeFileService.RunOperationAsync(files, tasks, FileOperationPresentation.Copy, new(BackgroundTaskKind.Copy,
            Services.Impl.LocalizationText.Get("复制 {0} 项", paths.Length), paths, destinationDirectory),
            _ => CopyCoreAsync(paths, destinationDirectory));
    }

    private async Task<FileOperationResult> CopyCoreAsync(
        IReadOnlyList<string> sourcePaths, string destinationDirectory)
    {
        if (sourcePaths.Count == 0) return new([], [], []);
        var trackProgress = !VirtualPath.IsRemotePath(destinationDirectory)
            && sourcePaths.All(path => !VirtualPath.IsRemotePath(path));
        var task = trackProgress ? tasks?.AddTask($"粘贴：复制 {sourcePaths.Count} 项", BackgroundTaskKind.Copy) : null;
        var token = task?.Cts.Token ?? FileTaskContext.Current!.CancellationToken;
        var outputs = new List<string>(sourcePaths.Count);
        var warnings = new List<string>();
        var failed = new List<string>();
        var index = 0;
        try
        {
            var skippedCount = 0;
            for (; index < sourcePaths.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var itemIndex = index;
                var itemSkipped = 0;
                var progress = task == null ? null : new FileProgress(value =>
                {
                    itemSkipped = value.SkippedCount;
                    var skipped = skippedCount + itemSkipped;
                    tasks!.UpdateProgress(task.Id,
                        (itemIndex * 100d + value.Percentage) / sourcePaths.Count, value.CurrentFile,
                        skipped == 0 ? null : Impl.LocalizationText.Get("复制 {0} 项（已跳过 {1} 个运行时通信文件）", sourcePaths.Count, skipped));
                });
                var sourcePath = sourcePaths[index];
                var context = FileTaskContext.Current!;
                var destination = await context.StepAsync("copy-item:" + sourcePath, () => files.CopyWithProgressAsync(sourcePath,
                    destinationDirectory, progress, token));
                if (context.ResultFor(sourcePath)?.State == FileTaskItemState.Skipped) continue;
                if (history != null) await context.StepAsync("copy-history:" + sourcePath, async () =>
                { await history.RecordCreatedAsync(destination, true); return true; });
                context.ReportItem(sourcePath, destination, FileTaskItemState.Completed);
                outputs.Add(destination);
                skippedCount += itemSkipped;
                if (tags != null && !VirtualPath.IsRemotePath(destinationDirectory) && files is not CompositeFileService { HandlesConflicts: true })
                {
                    try { await tags.CopyPathAsync(sourcePaths[index], destination, CancellationToken.None); }
                    catch (Exception ex)
                    {
                        warnings.Add($"{destination}：标签未同步（{ex.Message}）");
                        logger?.LogError(ex, "Failed to copy tags for {Path}", destination);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            if (task != null)
            {
                try { tasks!.CompleteTask(task.Id); }
                catch (Exception ex)
                {
                    warnings.Add($"任务进度状态未更新：{ex.Message}");
                    logger?.LogError(ex, "Failed to complete copy task status");
                }
            }
            return new(outputs, failed, warnings);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await RecordPartialCopiesAsync(sourcePaths, outputs);
            if (task != null) tasks!.CancelTask(task.Id);
            throw new OperationCanceledException($"复制已取消；已完成：{string.Join("、", outputs)}", token);
        }
        catch (Exception ex)
        {
            await RecordPartialCopiesAsync(sourcePaths, outputs);
            if (FileTaskContext.Current is { } context)
                foreach (var pending in sourcePaths.Skip(index))
                    context.ReportItem(pending, context.Results.FirstOrDefault(i => i.Source == pending)?.Destination,
                        pending == sourcePaths[index] ? FileTaskItemState.Failed : FileTaskItemState.NotAttempted,
                        pending == sourcePaths[index] ? ex.Message : null);
            if (task != null)
                tasks!.FailTask(task.Id,
                    ex is AggregateException aggregate ? $"复制未完整完成，{aggregate.InnerExceptions.Count} 项失败" : ex.Message,
                    ex.ToString());
            logger?.LogError(ex, "Copy failed");
            if (index < sourcePaths.Count) failed.Add(sourcePaths[index]);
            throw new FileOperationPartialException(new(outputs, failed, warnings,
                sourcePaths.Skip(index + 1).ToArray()), ex);
        }
        finally { changes?.NotifyChanged([destinationDirectory], null); }
    }

    private async Task RecordPartialCopiesAsync(IReadOnlyList<string> sources, IReadOnlyList<string> completed)
    {
        if (history == null || FileTaskContext.Current is not { } context) return;
        foreach (var source in sources)
        {
            var result = context.Results.FirstOrDefault(i => i.Source == source && i.Destination != null);
            if (result?.Destination is not { } output || completed.Contains(output) || VirtualPath.IsRemotePath(output)) continue;
            try { await history.RecordCreatedAsync(output, true); }
            catch (Exception ex) { context.Warnings.Add(ex.Message); }
        }
    }

    private sealed class FileProgress(Action<FileOperationProgress> report) : IProgress<FileOperationProgress>
    {
        public void Report(FileOperationProgress value) => report(value);
    }

    public Task DeleteToTrashAsync(IReadOnlyList<FileSystemEntry> entries,
        string currentPath, Action<string>? setStatus = null, FileListViewModel? refreshedViewModel = null)
    {
        var captured = entries.ToArray();
        return CompositeFileService.RunOperationAsync(files, tasks, FileOperationPresentation.Trash, new(BackgroundTaskKind.Delete,
            Services.Impl.LocalizationText.Get("删除 {0} 项", captured.Length), captured.Select(e => e.FullPath).ToArray()),
            async _ => { await DeleteCoreAsync(captured, currentPath, setStatus, refreshedViewModel); return true; });
    }

    private async Task DeleteCoreAsync(IReadOnlyList<FileSystemEntry> entries,
        string currentPath, Action<string>? setStatus = null,
        FileListViewModel? refreshedViewModel = null)
    {
        var paths = entries.Select(entry => entry.FullPath).Distinct(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) return;
        var deletedPaths = new List<string>(paths.Length);
        var tagUpdates = new List<(string Source, string? Destination)>(paths.Length);
        var historyBatch = new List<(string OriginalPath, string TrashPath)>(paths.Length);
        var completed = false;
        var metadataFailures = 0;
        var handledByCompositeBatch = files is CompositeFileService;
        try
        {
            const int chunkSize = 2000;
            if (files is IBatchTrashFileService batchFiles)
            {
                try
                {
                    for (var offset = 0; offset < paths.Length; offset += chunkSize)
                    {
                        var count = Math.Min(chunkSize, paths.Length - offset);
                        var chunk = offset == 0 && count == paths.Length
                            ? paths
                            : paths[offset..(offset + count)];
                        var ct = FileTaskContext.Current?.CancellationToken ?? CancellationToken.None;
                        var results = await batchFiles.TrashManyAsync(chunk, ct).ConfigureAwait(false);
                        string? firstError = null;
                        int firstErrorCode = 0;
                        string? firstErrorPath = null;
                        var hasSkipped = false;
                        foreach (var r in results)
                        {
                            if (r.Skipped)
                            {
                                hasSkipped = true;
                                continue;
                            }
                            if (!string.IsNullOrEmpty(r.Error))
                            {
                                if (firstError == null)
                                {
                                    firstError = r.Error;
                                    firstErrorCode = r.ErrorCode;
                                    firstErrorPath = r.SourcePath;
                                }
                                if (!handledByCompositeBatch)
                                {
                                    var itemErr = r.ErrorCode is 13 or 1 && OperatingSystem.IsMacOS()
                                        ? MacExplorer.Services.Impl.FileOperationErrors.AdminPermissionMessage : r.Error;
                                    FileTaskContext.Current?.ReportItem(r.SourcePath, null, FileTaskItemState.Failed, itemErr);
                                }
                                continue;
                            }
                            if (!handledByCompositeBatch)
                                FileTaskContext.Current?.ReportItem(r.SourcePath, r.TrashPath, FileTaskItemState.Completed);
                            deletedPaths.Add(r.SourcePath);
                            tagUpdates.Add((r.SourcePath, r.TrashPath));
                            if (!handledByCompositeBatch)
                                historyBatch.Add((r.SourcePath, r.TrashPath ?? ""));
                        }
                        if (firstError != null)
                        {
                            if (firstErrorPath != null && FileTaskContext.Current != null)
                                FileTaskContext.Current.Task.CurrentFile = firstErrorPath;
                            if (firstErrorCode is 13 or 1 && OperatingSystem.IsMacOS())
                                throw MacExplorer.Services.Impl.FileOperationErrors.CreateAdminPermissionException(firstErrorCode);
                            throw new IOException(firstError);
                        }
                        if (hasSkipped)
                            ct.ThrowIfCancellationRequested();
                    }
                }
                finally
                {
                    if (!handledByCompositeBatch && history != null && historyBatch.Count > 0)
                    {
                        try { await history.RecordTrashBatchAsync(historyBatch); }
                        catch (Exception ex)
                        {
                            metadataFailures++;
                            logger?.LogError(ex, "Failed to record trash history batch for {Count} items", historyBatch.Count);
                        }
                    }
                }
            }
            else
            {
                foreach (var path in paths)
                {
                    var trashed = await FileTaskContext.Current!.StepAsync("delete-item:" + path, () => FileTrash.MoveAsync(files, path));
                    FileTaskContext.Current.ReportItem(path, trashed, FileTaskItemState.Completed);
                    deletedPaths.Add(path);
                    tagUpdates.Add((path, trashed));
                    historyBatch.Add((path, trashed ?? ""));
                }
                if (history != null && historyBatch.Count > 0)
                {
                    try { await history.RecordTrashBatchAsync(historyBatch); }
                    catch (Exception ex)
                    {
                        metadataFailures++;
                        logger?.LogError(ex, "Failed to record trash history batch for {Count} items", historyBatch.Count);
                    }
                }
            }
            completed = true;
        }
        catch (Exception ex)
        {
            if (handledByCompositeBatch)
                CollectCompletedCompositeResults(paths, deletedPaths, tagUpdates);
            setStatus?.Invoke($"删除未全部完成（已删除 {deletedPaths.Count}/{paths.Length} 项）: {ex.Message}");
            throw;
        }
        finally
        {
            if (deletedPaths.Count > 0 && analysis != null)
            {
                try { await analysis.DeleteAnalysisForFilesAsync(deletedPaths); }
                catch (Exception ex)
                {
                    metadataFailures++;
                    logger?.LogError(ex, "Failed to delete AI analysis data for {Count} files", deletedPaths.Count);
                }
            }
            if (tags != null && tagUpdates.Count > 0)
            {
                try { await tags.UpdateOrDeletePathsBatchAsync(tagUpdates); }
                catch (Exception ex)
                {
                    metadataFailures++;
                    logger?.LogError(ex, "Failed to update/delete tags for {Count} files", tagUpdates.Count);
                }
            }
            var parentDirs = paths.Select(Path.GetDirectoryName).OfType<string>()
                .Distinct(StringComparer.Ordinal).ToArray();
            changes?.NotifyChanged(parentDirs.Length > 0 ? parentDirs : [currentPath],
                completed ? refreshedViewModel : null);
        }
        if (metadataFailures > 0)
            setStatus?.Invoke($"已删除 {deletedPaths.Count} 项，但有 {metadataFailures} 项历史或标签更新失败。");
    }

    private static void CollectCompletedCompositeResults(
        IReadOnlyList<string> paths,
        List<string> deletedPaths,
        List<(string Source, string? Destination)> tagUpdates)
    {
        if (FileTaskContext.Current is not { } context || context.Results.Count == 0) return;
        var pathSet = new HashSet<string>(paths, StringComparer.Ordinal);
        var seen = new HashSet<string>(deletedPaths, StringComparer.Ordinal);
        foreach (var result in context.Results.ToArray())
        {
            if (result.State != FileTaskItemState.Completed
                || !pathSet.Contains(result.Source)
                || !seen.Add(result.Source))
                continue;
            deletedPaths.Add(result.Source);
            tagUpdates.Add((result.Source, result.Destination));
        }
    }

    public Task MoveAsync(FileSystemEntry source, FileSystemEntry targetFolder,
        Action<string>? setStatus = null)
        => MoveCoreAsync(source, targetFolder, setStatus, throwOnMetadataFailure: true);

    public Task<FileOperationResult> MoveDetailedAsync(FileSystemEntry source, FileSystemEntry targetFolder,
        Action<string>? setStatus = null)
        => MoveCoreAsync(source, targetFolder, setStatus, throwOnMetadataFailure: false);

    private Task<FileOperationResult> MoveCoreAsync(FileSystemEntry source, FileSystemEntry targetFolder,
        Action<string>? setStatus, bool throwOnMetadataFailure)
        => CompositeFileService.RunOperationAsync(files, tasks, FileOperationPresentation.Move, new(BackgroundTaskKind.Move, Services.Impl.LocalizationText.Get("移动文件"),
            [source.FullPath], targetFolder.FullPath), _ => MoveItemCoreAsync(source, targetFolder, setStatus, throwOnMetadataFailure));

    private async Task<FileOperationResult> MoveItemCoreAsync(FileSystemEntry source, FileSystemEntry targetFolder,
        Action<string>? setStatus, bool throwOnMetadataFailure)
    {
        if (!targetFolder.IsDirectory) throw new InvalidOperationException("目标不是文件夹。");
        var movedPath = VirtualPath.IsRemotePath(targetFolder.FullPath)
            ? files.CombinePath(targetFolder.FullPath, Path.GetFileName(source.FullPath))
            : Path.Combine(targetFolder.FullPath, Path.GetFileName(source.FullPath));
        var warnings = new List<string>();
        try
        {
            await FileTaskContext.Current!.StepAsync("move-item:" + source.FullPath, async () =>
            { await files.MoveAsync(source.FullPath, targetFolder.FullPath); return true; });
            var actual = FileTaskContext.Current.Results.LastOrDefault(r => r.Source == source.FullPath);
            if (actual?.State == FileTaskItemState.Skipped) return new([], [], []);
            movedPath = actual?.Destination ?? movedPath;
            FileTaskContext.Current.ReportItem(source.FullPath, movedPath, FileTaskItemState.Completed);
        }
        catch (Exception ex)
        {
            setStatus?.Invoke($"移动失败: {ex.Message}");
            throw;
        }
        finally
        {
            changes?.NotifyChanged([Path.GetDirectoryName(source.FullPath) ?? "", targetFolder.FullPath], null);
        }
        try { if (tags != null && files is not CompositeFileService { HandlesConflicts: true }) await tags.UpdatePathAsync(source.FullPath, movedPath); }
        catch (Exception ex)
        {
            if (throwOnMetadataFailure) throw;
            warnings.Add($"标签未同步：{ex.Message}");
            logger?.LogError(ex, "Failed to update tags for {Path}", movedPath);
        }
        try { if (history != null) await history.RecordMoveAsync(source.FullPath, movedPath); }
        catch (Exception ex)
        {
            if (throwOnMetadataFailure) throw;
            warnings.Add($"移动历史未记录：{ex.Message}");
            logger?.LogError(ex, "Failed to record move for {Path}", movedPath);
        }
        if (warnings.Count > 0) setStatus?.Invoke($"已移动到 {movedPath}；{string.Join("；", warnings)}");
        return new([movedPath], [], warnings);
    }
}
