using Avalonia.Platform.Storage;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    internal bool TryExtractOnArchiveDoubleClick(FileSystemEntry entry)
    {
        if (IsBrowseOnly || IsArchiveView || IsTrashActive || entry.IsDirectory || entry.IsVirtual
            || !Path.IsPathFullyQualified(entry.FullPath) || _archiveService?.IsArchiveFile(entry.FullPath) != true
            || _settingsService?.Get(ArchivePreferences.ExtractOnDoubleClick, false) != true) return false;
        ExtractToNamedFolder(entry);
        return true;
    }

    internal Task<string?> ExtractAutomaticArchivePreviewAsync(string path, CancellationToken token)
    {
        var (archivePath, key) = ArchivePathHelper.Parse(path);
        return _archiveService is ArchiveService archive && DirectoryAccess.Current.CanAccess(archivePath)
            ? archive.ExtractThumbnailSourceAsync(archivePath, key, token)
            : Task.FromResult<string?>(null);
    }

    private Task ExtractArchiveItemAsync(FileSystemEntry entry)
    {
        var (path, key) = ArchivePathHelper.Parse(entry.FullPath);
        return QueueArchiveExtraction(path, new(Path.GetDirectoryName(path)!, ArchiveExtractionMode.NamedFolder, [key]), entry.Name);
    }

    internal async Task ExtractArchiveSelectionAsync(IReadOnlyList<FileSystemEntry> selected)
    {
        if (IsBrowseOnly || !IsArchiveView || _navigation.CurrentArchivePath is not { } path || selected.Count == 0) return;
        var relativeTo = _navigation.CurrentArchiveInternalPath ?? "";
        var keys = selected.Where(entry => ArchivePathHelper.IsArchivePath(entry.FullPath))
            .Select(entry => ArchivePathHelper.Parse(entry.FullPath))
            .Where(entry => entry.archivePath == path).Select(entry => entry.internalPath).ToArray();
        if (keys.Length > 0 && await PickArchiveDestinationAsync() is { } directory)
            await QueueArchiveExtraction(path, new(directory, ArchiveExtractionMode.CurrentFolder, keys, relativeTo));
    }

    private async Task<string?> PickArchiveDestinationAsync()
    {
        if (IsBrowseOnly || _topLevelWindow?.StorageProvider is not { CanPickFolder: true } storage) return null;
        var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("archive.extract_elsewhere"), AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    private Task QueueArchiveExtraction(string path, ArchiveExtractionOptions options, string? name = null, Action? onOpenFolder = null)
    {
        if (IsBrowseOnly) return Task.CompletedTask;
        var startPath = CurrentPath;
        var startLocation = _navigation.CurrentHistoryEntry;
        return _archive.QueueExtraction(path, options, async folder =>
        {
            _directoryChangeNotifier?.NotifyChanged([options.Directory], this);
            if (_disposed) return;
            var atStartLocation = CurrentPath == startPath && _navigation.CurrentHistoryEntry == startLocation;
            if (folder != null && atStartLocation
                && _settingsService?.Get(ArchivePreferences.OpenNamedFolderAfterExtraction, false) == true)
            {
                onOpenFolder?.Invoke();
                await NavigateToAsync(folder);
                return;
            }

            var isCurrentDirectory = SameArchivePath(CurrentPath, options.Directory);
            var treeBranchPath = !isCurrentDirectory ? FindExpandedTreeBranchPath(options.Directory) : null;
            if (isCurrentDirectory || treeBranchPath != null || (atStartLocation && options.EntryKeys == null))
            {
                if (treeBranchPath != null)
                    await RefreshTreeBranchAsync(treeBranchPath);
                else
                    await RefreshAsync();

                if (!_disposed && folder != null && atStartLocation
                    && CurrentPath == startPath && _navigation.CurrentHistoryEntry == startLocation)
                {
                    SelectExtractedFolder(folder);
                }
            }
        }, PromptPasswordAsync, name);
    }

    private void SelectExtractedFolder(string folder)
    {
        var target = FindSelectableEntry(folder);
        if (target == null) return;
        SetSelection([target], target);
        ScrollBehaviorAfterLoad = ScrollMode.ScrollToSelected;
        ScrollToSelectionRequested?.Invoke();
    }

    private FileSystemEntry? FindSelectableEntry(string path)
    {
        var normalized = Path.TrimEndingDirectorySeparator(path);
        FileSystemEntry? caseInsensitive = null;
        foreach (var entry in GetSelectableEntries())
        {
            var candidate = Path.TrimEndingDirectorySeparator(entry.FullPath);
            if (string.Equals(candidate, normalized, StringComparison.Ordinal))
                return entry;
            if (caseInsensitive == null && string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                caseInsensitive = entry;
        }
        return caseInsensitive;
    }

    private static bool SameArchivePath(string? left, string? right)
        => !string.IsNullOrEmpty(left) && !string.IsNullOrEmpty(right)
           && string.Equals(
               Path.TrimEndingDirectorySeparator(left),
               Path.TrimEndingDirectorySeparator(right),
               StringComparison.Ordinal);
}
