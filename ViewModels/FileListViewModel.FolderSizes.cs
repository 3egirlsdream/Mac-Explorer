using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private IFolderSizeService? _folderSizeService;
    private bool _folderSizeSubscribed;

    public string SearchScopeSummary
    {
        get
        {
            var backendName = _search.ActiveBackend switch
            {
                SearchBackendKind.Everything => "Everything",
                SearchBackendKind.NtfsMftUsn => LocalizationText.Get("search.backend.ntfs_short"),
                SearchBackendKind.LiveScan => LocalizationText.Get("search.backend.live_short"),
                _ => LocalizationText.Get("search.backend.builtin_short")
            };
            var label = _search.IsBackendFallback
                ? LocalizationText.Get("search.scope.backend_fallback", backendName)
                : backendName;
            return LocalizationText.Get("search.scope.summary", SearchScopePath, label);
        }
    }

    private void NotifySearchScopeSummaryChanged()
        => OnPropertyChanged(nameof(SearchScopeSummary));

    internal IFolderSizeService? ResolveFolderSizeService()
    {
        if (_disposed) return null;
        if (_folderSizeService == null)
        {
            _folderSizeService = App.Services?.GetService<IFolderSizeService>();
            if (_folderSizeService != null && !_folderSizeSubscribed)
            {
                _folderSizeSubscribed = true;
                _folderSizeService.SizesUpdated += OnFolderSizesUpdated;
                _folderSizeService.StateChanged += OnFolderSizeStateChanged;
            }
        }
        return _folderSizeService;
    }

    internal void UnsubscribeFolderSizes()
    {
        ReleaseFolderSizeViewport();
        if (_folderSizeService != null && _folderSizeSubscribed)
        {
            _folderSizeService.SizesUpdated -= OnFolderSizesUpdated;
            _folderSizeService.StateChanged -= OnFolderSizeStateChanged;
        }
        _folderSizeSubscribed = false;
        _folderSizeService = null;
    }

    private CancellationTokenSource? _folderViewport;
    private bool _sizesEnabled;
    internal bool IsFolderSizeEnabled => _folderSizeService?.IsEnabled ?? _sizesEnabled;
    private bool _sizeSortPending;
    private int _sizeSortVersion;
    private readonly Dictionary<string, FileSystemEntry> _visibleFolders = new(PlatformPath.Comparer);

    internal void ReleaseFolderSizeViewport()
    {
        _folderViewport?.Cancel();
        _folderViewport = null;
        _sizeSortVersion++;
        _sizeSortPending = false;
        _visibleFolders.Clear();
        _folderSizeService?.ReleaseViewport(this);
    }

    private bool IsFolderSizeEligibleDirectory(string? path)
        => !string.IsNullOrEmpty(path) && !IsHomePage && !IsCustomWorkspacePage && !IsSmbHostView && !IsRemoteView
           && Path.IsPathFullyQualified(path) && !VirtualPath.IsRemotePath(path);

    private static void HydrateAndApplyFolderSizesOffThread(
        IFolderSizeService service,
        IReadOnlyList<FileSystemEntry> entries,
        CancellationToken ct)
    {
        if (!service.IsEnabled || entries.Count == 0) return;
        List<string>? folderPaths = null;
        for (var i = 0; i < entries.Count; i++)
        {
            if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            if (!entry.IsFolder || entry.IsVirtual || entry.IsSymbolicLink || !Path.IsPathFullyQualified(entry.FullPath))
                continue;
            (folderPaths ??= []).Add(entry.FullPath);
        }
        if (folderPaths == null) return;
        service.HydrateCache(folderPaths);
        ct.ThrowIfCancellationRequested();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (!entry.IsFolder || entry.IsVirtual || entry.IsSymbolicLink || !Path.IsPathFullyQualified(entry.FullPath))
                continue;
            var snap = service.GetCached(entry.FullPath);
            if (snap.Bytes is not null && (entry.CachedFolderSizeBytes != snap.Bytes || entry.CachedFolderSizeState != snap.State))
                entry.ApplyCachedFolderSize(snap.Bytes, snap.State);
        }
    }

    private void ApplyCachedFolderSizesToEntries(IReadOnlyList<FileSystemEntry> entries, string? parentDirectory)
    {
        ReleaseFolderSizeViewport();
        var service = ResolveFolderSizeService();
        _sizesEnabled = service?.IsEnabled == true;
        if (!_sizesEnabled || string.IsNullOrEmpty(parentDirectory)) return;
        service!.NotifyForegroundActivity();
        if (SortField != SortField.Size) return;
        bool changed = false;
        foreach (var entry in entries)
        {
            if (!entry.IsFolder || entry.IsVirtual || service.GetCached(entry.FullPath) is not { Bytes: not null } snap ||
                entry.CachedFolderSizeBytes == snap.Bytes && entry.CachedFolderSizeState == snap.State) continue;
            entry.ApplyCachedFolderSize(snap.Bytes, snap.State);
            changed = true;
        }
        if (changed) ScheduleSizeSort();
    }

    internal async Task RequestFolderSizeViewportAsync(IReadOnlyList<FileSystemEntry> rows, int first, int end)
    {
        if (_disposed || IsHomePage || IsCustomWorkspacePage || IsSmbHostView || IsRemoteView ||
            ResolveFolderSizeService() is not { IsEnabled: true } service || end <= first)
        {
            ReleaseFolderSizeViewport();
            return;
        }
        _folderViewport?.Cancel();
        var expectedPath = CurrentPath;
        var expectedGeneration = Volatile.Read(ref _directoryWorkGeneration);
        using var request = _folderViewport = new CancellationTokenSource();
        try
        {
            await Task.Delay(85, request.Token);
            if (_disposed || request.IsCancellationRequested ||
                IsHomePage || IsCustomWorkspacePage || IsSmbHostView || IsRemoteView ||
                !PlatformPath.PathsEqual(CurrentPath, expectedPath) ||
                Volatile.Read(ref _directoryWorkGeneration) != expectedGeneration ||
                !service.IsEnabled)
                return;

            _visibleFolders.Clear();
            var paths = new List<string>();
            var span = end - first;
            bool changed = false;
            Collect(first, end);
            Collect(end, end + span);
            Collect(first - span, first);
            await service.RequestViewportAsync(this, expectedPath, paths, request.Token);
            if (changed && !request.IsCancellationRequested && !_disposed &&
                PlatformPath.PathsEqual(CurrentPath, expectedPath) &&
                Volatile.Read(ref _directoryWorkGeneration) == expectedGeneration)
            {
                if (_folderViewport == request) _folderViewport = null;
                NotifySizeChanges();
            }

            void Collect(int from, int to)
            {
                for (int i = Math.Max(0, from); i < Math.Min(to, rows.Count); i++)
                {
                    var entry = rows[i];
                    if (!entry.IsFolder || entry.IsVirtual || entry.IsSymbolicLink || !Path.IsPathFullyQualified(entry.FullPath)) continue;
                    var norm = PlatformPath.Normalize(entry.FullPath);
                    _visibleFolders[norm] = entry;
                    paths.Add(norm);
                    var snap = service.GetCached(norm);
                    if (snap.Bytes == entry.CachedFolderSizeBytes && snap.State == entry.CachedFolderSizeState) continue;
                    entry.ApplyCachedFolderSize(snap.Bytes, snap.State);
                    changed = true;
                }
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally { if (_folderViewport == request) _folderViewport = null; }
    }

    private void NotifySizeChanges()
    {
        FolderSizesRefreshed?.Invoke();
        ScheduleSizeSort();
    }

    private void ScheduleSizeSort()
    {
        if (_sizeSortPending || SortField != SortField.Size) return;
        _sizeSortPending = true;
        var version = ++_sizeSortVersion;
        var expectedGeneration = Volatile.Read(ref _directoryWorkGeneration);
        var expectedPath = CurrentPath;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await Task.Delay(120);
                if (version != _sizeSortVersion) return;
                _sizeSortPending = false;
                if (_disposed || SortField != SortField.Size || IsDirectoryLoading || IsSearchMode
                    || Volatile.Read(ref _directoryWorkGeneration) != expectedGeneration
                    || !PlatformPath.PathsEqual(CurrentPath, expectedPath))
                    return;
                var selection = CaptureEntryLoadSelectionState();
                ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
                SnapshotApplying?.Invoke();
                _sortFilter.ApplySortAndGroup(sorted => Entries = sorted);
                var selected = GetSelectableEntries().Where(e => selection.SelectedPaths.Contains(e.FullPath)).ToArray();
                ReplaceSelection(selected, selected.FirstOrDefault(e => e.FullPath == selection.AnchorPath));
                SnapshotApplied?.Invoke();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Deferred folder size sort failed: {ex.Message}");
            }
            finally
            {
                if (version == _sizeSortVersion)
                    _sizeSortPending = false;
            }
        }, DispatcherPriority.Background);
    }

    private void OnFolderSizesUpdated(IReadOnlyList<string> updatedPaths)
    {
        if (_disposed || updatedPaths.Count == 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var service = ResolveFolderSizeService();
            if (service is not { IsEnabled: true }) return;
            var changed = false;
            foreach (var path in updatedPaths)
            {
                var norm = PlatformPath.Normalize(path);
                if (!_visibleFolders.TryGetValue(norm, out var entry)) continue;
                var snap = service.GetCached(norm);
                if (entry.CachedFolderSizeBytes == snap.Bytes && entry.CachedFolderSizeState == snap.State) continue;
                entry.ApplyCachedFolderSize(snap.Bytes, snap.State);
                changed = true;
            }
            if (changed) NotifySizeChanges();
        }, DispatcherPriority.Background);
    }

    private void OnFolderSizeStateChanged()
    {
        if (_disposed || _folderSizeService?.IsEnabled == _sizesEnabled) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var service = ResolveFolderSizeService();
            if (service == null || service.IsEnabled == _sizesEnabled) return;
            _sizesEnabled = service.IsEnabled;
            if (!service.IsEnabled)
            {
                ReleaseFolderSizeViewport();
                foreach (var entry in Entries)
                    if (entry.IsFolder) entry.ApplyCachedFolderSize(null, FolderSizeState.None);
                NotifySizeChanges();
            }
            else if (!IsHomePage && !IsCustomWorkspacePage && !IsSmbHostView && !IsRemoteView)
            {
                ApplyCachedFolderSizesToEntries(Entries, _navigation.CurrentPath);
                NotifySizeChanges();
            }
        }, DispatcherPriority.Background);
    }

    internal event Action? FolderSizesRefreshed;
}
