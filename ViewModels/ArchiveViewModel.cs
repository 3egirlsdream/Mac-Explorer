using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class ArchiveViewModel : ObservableObject
{
    private readonly IArchiveService? _archiveService;
    private readonly IBackgroundTaskManager? _taskManager;
    private readonly HomeWorkspaceService? _homeWorkspace;
    internal Guid? TaskOriginId { get; set; }

    [ObservableProperty]
    private bool _isCompressDialogVisible;

    [ObservableProperty]
    private CompressOptions? _pendingCompressOptions;

    public ArchiveViewModel(
        IArchiveService? archiveService = null,
        IBackgroundTaskManager? taskManager = null,
        IApplicationLauncherService? launcherService = null,
        IFileService? fileService = null,
        HomeWorkspaceService? homeWorkspace = null)
    {
        _archiveService = archiveService;
        _taskManager = taskManager;
        _homeWorkspace = homeWorkspace;
    }

    public async Task<bool> NavigateToArchiveAsync(
        string archivePath,
        string internalPath,
        Action<string> setCurrentPath,
        Action updateBreadcrumbs,
        Action<ObservableCollection<FileSystemEntry>> applyEntries,
        Action<string> setStatus,
        Action<bool> setLoading,
        Func<Task<string?>> promptPassword)
    {
        if (_archiveService == null) return false;

        setLoading(true);

        try
        {
            var entries = await ArchivePasswordAccess.ReadAsync(_archiveService, archivePath,
                password => _archiveService.GetArchiveContentsAsync(archivePath, internalPath, password),
                promptPassword, browse: true, checkEncryption: true);

            setCurrentPath(ArchivePathHelper.Build(archivePath, internalPath));
            updateBreadcrumbs();
            applyEntries(new ObservableCollection<FileSystemEntry>(entries));
            return true;
        }
        catch (OperationCanceledException)
        {
            setStatus(LocalizationText.Get("archive.password_cancelled"));
            return false;
        }
        catch (Exception ex) when (ArchivePasswordAccess.IsPasswordError(ex))
        {
            setStatus(LocalizationText.Get("archive.wrong_password"));
            return false;
        }
        catch (Exception ex)
        {
            setStatus(LocalizationText.Get("archive.open_failed", ex.Message));
            return false;
        }
        finally { setLoading(false); }
    }

    internal Task QueueExtraction(string path, ArchiveExtractionOptions options, Func<string?, Task> onFinished,
        Func<Task<string?>> promptPassword, string? displayName = null)
    {
        if (_archiveService == null || _taskManager == null) return Task.CompletedTask;
        _ = ObserveArchiveTaskAsync(FileTaskContext.RunAsync(_taskManager,
            new(BackgroundTaskKind.Extract, LocalizationText.Get("正在解压..."), [path], options.Directory, displayName)
            {
                OriginId = TaskOriginId
            }, async context =>
            {
                var progress = new Progress<ArchiveProgress>(p =>
                    _taskManager.UpdateProgress(context.Task.Id, p.Percentage, p.CurrentFile));
                string? folder = null;
                try
                {
                    folder = await ArchivePasswordAccess.ReadAsync(_archiveService, path,
                        password => _archiveService.ExtractAsync(path, options, progress, context.CancellationToken, password),
                        async () =>
                        {
                            _taskManager.UpdateProgress(context.Task.Id, context.Task.Progress, LocalizationText.Get("archive.wait_password"));
                            return await promptPassword();
                        }, context.CancellationToken);
                    if (_homeWorkspace != null && !context.CancellationToken.IsCancellationRequested)
                    {
                        var extractedFiles = context.Results
                            .Where(item => item.State == FileTaskItemState.Completed && !string.IsNullOrWhiteSpace(item.Destination))
                            .Select(item => item.Destination!)
                            .Distinct(StringComparer.Ordinal)
                            .OrderBy(p => p.Count(c => c == Path.DirectorySeparatorChar))
                            .ThenBy(p => p, StringComparer.Ordinal)
                            .ToArray();
                        if (extractedFiles.Length > 0)
                            await _homeWorkspace.RecordFilesModifiedAsync(extractedFiles, maxCount: 5);
                    }
                    return true;
                }
                finally
                {
                    await RunOnUiThreadAsync(() => onFinished(context.CancellationToken.IsCancellationRequested ? null : folder));
                }
            }));
        return Task.CompletedTask;
    }

    internal Task ExportClipboardEntriesAsync(string path, ArchiveExtractionOptions options)
    {
        var request = new FileTaskRequest(BackgroundTaskKind.Extract, LocalizationText.Get("拷贝"), [path], options.Directory)
        {
            AllowRetry = false,
            OriginId = TaskOriginId
        };
        return FileTaskContext.RunAsync(_taskManager, request, async context =>
        {
            var progress = new Progress<ArchiveProgress>(value =>
                _taskManager?.UpdateProgress(context.Task.Id, value.Percentage, value.CurrentFile));
            await _archiveService!.ExtractAsync(path, options, progress, context.CancellationToken);
            return true;
        });
    }

    internal Task<T> RunZipMutationAsync<T>(string path, Func<CancellationToken, Action<double>, Task<T>> mutate,
        CancellationToken token = default, IReadOnlyList<string>? sources = null)
    {
        var operation = new FileOperationDisplay(FileOperationPresentation.ArchiveUpdate);
        var request = new FileTaskRequest(BackgroundTaskKind.Generic, LocalizationText.Get("operation.ArchiveUpdate"), sources ?? [], path)
        {
            Operation = operation,
            AllowRetry = false,
            OriginId = TaskOriginId
        };
        return FileTaskContext.RunAsync(_taskManager, request, async context =>
        {
            var result = await mutate(context.CancellationToken, progress =>
            {
                operation.Preparing = false;
                _taskManager?.UpdateProgress(context.Task.Id, progress * 100, Path.GetFileName(path));
            });
            if (_homeWorkspace != null)
                await _homeWorkspace.RecordFileModifiedAsync(path);
            return result;
        }, token);
    }

    public async Task<string?> ExtractEntryToTempWithPasswordAsync(string archivePath, string entryKey,
        Func<Task<string?>> promptPassword)
    {
        if (_archiveService == null) return null;
        try
        {
            return await ArchivePasswordAccess.ReadAsync(_archiveService, archivePath,
                password => _archiveService.ExtractEntryToTempAsync(archivePath, entryKey, password), promptPassword);
        }
        catch (OperationCanceledException) { return null; }
    }

    public void ShowCompressDialog(
        IReadOnlyList<FileSystemEntry> selectedEntries,
        FileSystemEntry? contextMenuEntry,
        FileTag? currentTag, ArchiveFormat defaultFormat = ArchiveFormat.Zip)
    {
        var entries = selectedEntries.Count > 0
            ? selectedEntries
            : contextMenuEntry != null ? [contextMenuEntry] : [];
        var sources = entries.Select(e => e.FullPath).ToList();
        if (sources.Count == 0 || sources.Any(path => !Path.IsPathFullyQualified(path))
            || Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(sources[0])) is not { } outputDir) return;

        var defaultName = sources.Count == 1
            ? GetDefaultArchiveName(entries[0])
            : Path.GetFileName(Path.TrimEndingDirectorySeparator(outputDir)) is { Length: > 0 } dirName
                ? dirName
                : "archive";

        PendingCompressOptions = new CompressOptions
        {
            Format = defaultFormat,
            ArchiveName = defaultName,
            OutputDirectory = outputDir,
            SourcePaths = sources,
            Tag = currentTag
        };
        IsCompressDialogVisible = true;
    }

    private static string GetDefaultArchiveName(FileSystemEntry entry)
    {
        var path = Path.TrimEndingDirectorySeparator(entry.FullPath);
        var fullName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fullName))
            return "archive";

        if (entry.IsDirectory || Directory.Exists(path))
            return fullName;

        var withoutExtension = Path.GetFileNameWithoutExtension(fullName);
        return string.IsNullOrEmpty(withoutExtension) ? fullName : withoutExtension;
    }

    public void ConfirmCompress(
        CompressOptions options,
        IFileTagService? tagService,
        IDirectoryChangeNotifier? directoryChangeNotifier,
        Func<Task> refreshCallback,
        Action<string> setStatus)
    {
        IsCompressDialogVisible = false;
        PendingCompressOptions = null;
        if (_archiveService == null || _taskManager == null) return;

        var tag = options.Tag;

        _ = ObserveArchiveTaskAsync(FileTaskContext.RunAsync(_taskManager,
            new(BackgroundTaskKind.Compress, Services.Impl.LocalizationText.Get("正在压缩..."),
                options.SourcePaths.ToArray(), options.OutputDirectory, options.OutputFileName)
            {
                OriginId = TaskOriginId
            }, async context =>
            {
                var progress = new Progress<ArchiveProgress>(p =>
                    _taskManager.UpdateProgress(context.Task.Id, p.Percentage, p.CurrentFile));
                var actualOutputPath = await context.StepAsync("archive-output", () =>
                    _archiveService.CompressAsync(options, progress, context.CancellationToken));
                if (tag != null && tagService != null)
                    try { await tagService.SetTagAsync([actualOutputPath], tag, true); }
                    catch (Exception ex) { context.Warnings.Add(ex.Message); }
                if (_homeWorkspace != null)
                    await _homeWorkspace.RecordFileModifiedAsync(actualOutputPath);
                context.ReportItem(string.Join(";", options.SourcePaths), actualOutputPath, FileTaskItemState.Completed);
                directoryChangeNotifier?.NotifyChanged([options.OutputDirectory], null);
                await RunOnUiThreadAsync(refreshCallback);
                return true;
            }));
    }

    private static async Task ObserveArchiveTaskAsync(Task task)
    {
        try { await task; }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
    }

    public void CancelCompressDialog()
    {
        IsCompressDialogVisible = false;
        PendingCompressOptions = null;
    }

    public void Reset()
    {
    }

    private static async Task RunOnUiThreadAsync(Func<Task> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            await action();
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await action();
                completion.SetResult();
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        await completion.Task;
    }
}
