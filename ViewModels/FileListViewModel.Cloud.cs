using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private ICloudDriveService? _cloudDriveService;
    private bool _cloudDriveSubscribed;

    internal ICloudDriveService CloudDrive
        => _cloudDriveService ??= App.Services?.GetService(typeof(ICloudDriveService)) as ICloudDriveService
            ?? NoOpCloudDriveService.Instance;

    internal void SetCloudDriveServiceForTests(ICloudDriveService service)
    {
        UnsubscribeCloudDrive();
        _cloudDriveService = service;
        SubscribeCloudDrive();
    }

    internal void SubscribeCloudDrive()
    {
        if (_cloudDriveSubscribed) return;
        var service = CloudDrive;
        if (!service.IsSupported) return;
        service.ItemStateChanged += OnCloudItemStateChanged;
        _cloudDriveSubscribed = true;
    }

    internal void UnsubscribeCloudDrive()
    {
        if (!_cloudDriveSubscribed || _cloudDriveService == null) return;
        _cloudDriveService.ItemStateChanged -= OnCloudItemStateChanged;
        _cloudDriveSubscribed = false;
    }

    public event Action? CloudVisualStateChanged;

    private void OnCloudItemStateChanged(string path, CloudItemState state)
    {
        if (_disposed) return;
        var norm = Path.TrimEndingDirectorySeparator(PlatformPath.Normalize(path));
        var updated = false;

        void Apply(FileSystemEntry entry)
        {
            if (entry.IsDirectory || string.IsNullOrEmpty(entry.FullPath)) return;
            var entryNorm = Path.TrimEndingDirectorySeparator(PlatformPath.Normalize(entry.FullPath));
            if (!PlatformPath.PathsEqual(entryNorm, norm)) return;

            var downloading = state == CloudItemState.Downloading;
            var cloudOnly = state switch
            {
                CloudItemState.Local => false,
                CloudItemState.CloudOnly => true,
                CloudItemState.Downloading => true,
                CloudItemState.Error => CloudDrive.IsCloudOnly(entry.FullPath),
                _ => entry.IsCloudOnly
            };

            if (entry.IsCloudDownloading != downloading || entry.IsCloudOnly != cloudOnly)
            {
                entry.IsCloudDownloading = downloading;
                entry.IsCloudOnly = cloudOnly;
                if (state == CloudItemState.Local)
                    entry.RaiseIconBindingChanged();
                updated = true;
            }
        }

        foreach (var entry in Entries)
            Apply(entry);
        foreach (var row in TreeRows)
            Apply(row.Entry);
        foreach (var col in MillerColumns)
            foreach (var entry in col.Entries)
                Apply(entry);

        if (updated || state == CloudItemState.Local)
            CloudVisualStateChanged?.Invoke();
    }

    internal void SyncActiveCloudDownloadStates(IEnumerable<FileSystemEntry> entries)
    {
        if (!CloudDrive.IsSupported) return;
        foreach (var entry in entries)
        {
            if (entry.IsDirectory || string.IsNullOrEmpty(entry.FullPath)) continue;
            if (CloudDrive.IsDownloading(entry.FullPath))
            {
                entry.IsCloudDownloading = true;
                entry.IsCloudOnly = true;
            }
        }
    }

    private bool ShouldBlockCloudAction(FileSystemEntry entry, CloudFileAction action)
        => CloudDrive.IsSupported && CloudDrive.ShouldBlockAction(entry, action);

    private bool ShouldBlockAnyCloudAction(IEnumerable<FileSystemEntry> entries, CloudFileAction action)
        => CloudDrive.IsSupported && entries.Any(entry => CloudDrive.ShouldBlockAction(entry, action));

    private bool TryInterceptCloudOpen(FileSystemEntry entry)
    {
        if (!CloudDrive.IsSupported || entry.IsDirectory) return false;
        if (!entry.IsCloudOnly && !entry.IsCloudDownloading && !CloudDrive.IsCloudOnly(entry.FullPath))
            return false;

        // Already downloading: ignore repeat clicks without adding any extra UI notice.
        if (entry.IsCloudDownloading || CloudDrive.IsDownloading(entry.FullPath))
            return true;

        var targetPath = entry.FullPath;
        _ = CloudDrive.EnsureDownloadedAsync(targetPath, onReady: () => OpenDownloadedEntryAsync(entry, targetPath));
        return true;
    }

    private async Task OpenDownloadedEntryAsync(FileSystemEntry entry, string targetPath)
    {
        if (_disposed) return;
        if (_archiveService?.IsArchiveFile(targetPath) == true)
        {
            await NavigateToAsync(ArchivePathHelper.Build(targetPath, ""));
            return;
        }
        if (_launcherService != null)
            await _launcherService.OpenFileAsync(targetPath);
    }

    private bool TryInterceptCloudQuickLook(FileSystemEntry entry)
    {
        if (!CloudDrive.IsSupported || entry.IsDirectory) return false;
        if (!entry.IsCloudOnly && !entry.IsCloudDownloading && !CloudDrive.IsCloudOnly(entry.FullPath))
            return false;

        if (entry.IsCloudDownloading || CloudDrive.IsDownloading(entry.FullPath))
            return true;

        var targetPath = entry.FullPath;
        _ = CloudDrive.EnsureDownloadedAsync(targetPath, onReady: async () =>
        {
            if (_disposed || _quickLookService == null) return;
            await _quickLookService.PreviewFileAsync(targetPath);
        });
        return true;
    }

    private List<ContextMenuAction> BuildCloudContextMenuActions(FileSystemEntry entry)
    {
        var actions = new List<ContextMenuAction>();
        if (!CloudDrive.IsSupported || entry.IsDirectory || entry.IsVirtual || IsArchiveView || IsRemoteView)
            return actions;
        if (string.IsNullOrWhiteSpace(entry.FullPath) || !Path.IsPathFullyQualified(entry.FullPath))
            return actions;

        // Strictly never display any "downloading" text/item outside Background Tasks.
        if (entry.IsCloudDownloading || CloudDrive.IsDownloading(entry.FullPath))
            return actions;

        var isCloudOnly = entry.IsCloudOnly || CloudDrive.IsCloudOnly(entry.FullPath);
        if (isCloudOnly)
        {
            var path = entry.FullPath;
            actions.Add(new ContextMenuAction
            {
                Label = LocalizationText.Get("icloud.download_now"),
                IconSvg = MacExplorer.Assets.Icons.CloudArrowDown,
                Execute = () =>
                {
                    _ = CloudDrive.EnsureDownloadedAsync(path);
                    return Task.CompletedTask;
                }
            });
        }
        else if (CloudDrive.IsInICloudDrive(entry.FullPath))
        {
            var path = entry.FullPath;
            actions.Add(new ContextMenuAction
            {
                Label = LocalizationText.Get("icloud.evict_local"),
                IconSvg = MacExplorer.Assets.Icons.CloudDismiss,
                Execute = () => CloudDrive.EvictAsync(path)
            });
        }

        return actions;
    }

    private bool IsEntryDownloadingFromCloud(FileSystemEntry entry)
        => CloudDrive.IsSupported && !entry.IsDirectory
            && (entry.IsCloudDownloading || CloudDrive.IsDownloading(entry.FullPath));

    private bool ShouldBlockCloudMove(IEnumerable<FileSystemEntry> entries, string destinationDirectory)
    {
        if (!CloudDrive.IsSupported) return false;
        foreach (var entry in entries)
        {
            if (entry.IsDirectory) continue;
            if (IsEntryDownloadingFromCloud(entry)) return true;
            if ((entry.IsCloudOnly || CloudDrive.IsCloudOnly(entry.FullPath))
                && _fileService.IsCrossVolume(entry.FullPath, destinationDirectory))
                return true;
        }
        return false;
    }

    private bool ShouldBlockCloudPathsMove(IEnumerable<string> paths, string destinationDirectory)
    {
        if (!CloudDrive.IsSupported) return false;
        foreach (var path in paths)
        {
            if (Directory.Exists(path)) continue;
            if (CloudDrive.IsDownloading(path)) return true;
            if (CloudDrive.IsCloudOnly(path) && _fileService.IsCrossVolume(path, destinationDirectory))
                return true;
        }
        return false;
    }

    private IReadOnlyList<ContextMenuAction> WrapCloudOpenWithActions(FileSystemEntry entry, IReadOnlyList<ContextMenuAction> items)
    {
        if (!CloudDrive.IsSupported || entry.IsDirectory || items.Count == 0) return items;
        var wrapped = new List<ContextMenuAction>(items.Count);
        foreach (var item in items)
        {
            if (item.Execute == null || !item.IsEnabled)
            {
                wrapped.Add(item);
                continue;
            }
            var original = item.Execute;
            var targetPath = entry.FullPath;
            wrapped.Add(new ContextMenuAction
            {
                Label = item.Label,
                TagTreePaths = item.TagTreePaths,
                ToolTip = item.ToolTip,
                IconSvg = item.IconSvg,
                IconColor = item.IconColor,
                IconImage = item.IconImage,
                IconBase64 = item.IconBase64,
                LoadIconBase64Async = item.LoadIconBase64Async,
                LoadIconGroupAsync = item.LoadIconGroupAsync,
                ShortcutText = item.ShortcutText,
                ShortcutId = item.ShortcutId,
                Tag = item.Tag,
                IsEnabled = !IsEntryDownloadingFromCloud(entry),
                IsSeparator = item.IsSeparator,
                IsCheckable = item.IsCheckable,
                IsChecked = item.IsChecked,
                IsIndeterminate = item.IsIndeterminate,
                IsQuickAction = item.IsQuickAction,
                SubItems = item.SubItems,
                LoadSubItemsAsync = item.LoadSubItemsAsync,
                ReloadParentSubmenu = item.ReloadParentSubmenu,
                Execute = () =>
                {
                    if (!entry.IsCloudOnly && !entry.IsCloudDownloading && !CloudDrive.IsCloudOnly(targetPath))
                        return original();
                    if (entry.IsCloudDownloading || CloudDrive.IsDownloading(targetPath))
                        return Task.CompletedTask;
                    _ = CloudDrive.EnsureDownloadedAsync(targetPath, onReady: () => _disposed ? Task.CompletedTask : original());
                    return Task.CompletedTask;
                }
            });
        }
        return wrapped;
    }
}
