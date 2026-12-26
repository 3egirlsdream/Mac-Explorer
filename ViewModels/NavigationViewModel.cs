using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.ViewModels;

public sealed class NavigationHistoryEntry
{
    internal DirectoryPreferences? Preferences { get; set; }
    public string Path { get; set; } = string.Empty;
    public bool IsHomePage { get; set; }
    public bool IsSearchMode { get; set; }
    public string SearchQuery { get; set; } = string.Empty;
    public string? SearchRootPath { get; set; }
    public bool WasHomePageBeforeSearch { get; set; }
    public IReadOnlyList<FileSystemEntry> SearchResults { get; set; } = [];
    public bool HasSearchResultsSnapshot { get; internal set; } = true;
    internal long SearchSnapshotBytes { get; set; }
    public string? SelectedEntryPath { get; set; }
    public string? SelectedEntryName { get; set; }
    public double? SelectedEntryViewportY { get; set; }
    public double? SelectedEntryScrollOffsetY { get; set; }
}

public partial class NavigationViewModel : ObservableObject, IMemoryDiagnosticSource
{
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;
    internal long DiagnosticId => _memoryLifetime?.Id ?? 0;
    internal void ReleaseDiagnosticLifetime() => _memoryLifetime?.SetState(DiagnosticObjectState.Released);
    private readonly IFileService _fileService;
    private readonly IFrequentFolderService? _frequentFolderService;
    private readonly IFSEventsWatcher? _fsEventsWatcher;
    private readonly IDisplayNameService? _displayNameService;

    internal const int HistoryLimit = 100;
    internal const int SearchSnapshotLimit = 8;
    internal const long SearchSnapshotByteLimit = 4L * 1024 * 1024;
    internal int HistoryCount => _historyStack.Count;
    internal int SearchSnapshotCount => _historyStack.Count(e => e.IsSearchMode && e.HasSearchResultsSnapshot);
    internal long SearchSnapshotBytes => _historyStack.Sum(e => e.SearchSnapshotBytes);
    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState() => new("search-history", HistoryCount, SearchSnapshotBytes);

    // Navigation history
    private readonly List<NavigationHistoryEntry> _historyStack = [];
    private int _historyIndex = -1;
    private bool _isNavigatingHistory;
    private readonly Dictionary<string, string?> _pathSelectedEntries = new();
    private string? _watchedDirectory;
    private readonly Dictionary<string, string> _localizedNames = new(StringComparer.Ordinal);

    [ObservableProperty]
    private string _currentPath = "";

    [ObservableProperty]
    private bool _isHomePage = true;

    [ObservableProperty]
    private ObservableCollection<BreadcrumbSegment> _breadcrumbs = [];

    public string HomeDirectory => _fileService.HomeDirectory;

    public bool CanGoBack => _historyIndex > 0;
    public bool CanGoForward => _historyIndex < _historyStack.Count - 1;
    internal bool HasHistory => _historyStack.Count > 0;
    internal void ResetHistoryToCurrentLocation()
    {
        _historyStack.Clear();
        _historyIndex = -1;
        if (!string.IsNullOrEmpty(CurrentPath)) PushHistoryEntry(CreatePathHistoryEntry(CurrentPath));
        else NotifyHistoryChanged();
    }

    internal (TabHibernationHistoryItem[] Items, int Index) CaptureHibernationHistory()
    {
        if (_historyStack.Count == 0) return ([], -1);
        var items = new List<TabHibernationHistoryItem>(_historyStack.Count);
        var mappedIndex = -1;
        for (var i = 0; i < _historyStack.Count; i++)
        {
            var entry = _historyStack[i];
            if (entry.IsSearchMode)
                continue;
            if (!entry.IsHomePage && (string.IsNullOrWhiteSpace(entry.Path) || !Path.IsPathFullyQualified(entry.Path)))
                continue;
            if (i == _historyIndex) mappedIndex = items.Count;
            items.Add(new TabHibernationHistoryItem(
                entry.IsHomePage ? string.Empty : entry.Path,
                entry.SelectedEntryPath,
                entry.SelectedEntryViewportY,
                entry.SelectedEntryScrollOffsetY,
                entry.IsHomePage));
        }
        if (mappedIndex < 0 && items.Count > 0) mappedIndex = items.Count - 1;
        return (items.ToArray(), mappedIndex);
    }

    internal void RestoreHibernationHistory(TabHibernationHistoryItem[]? items, int index)
    {
        if (items == null || items.Length == 0) return;
        _historyStack.Clear();
        var mappedIndex = -1;
        for (var i = 0; i < items.Length && _historyStack.Count < HistoryLimit; i++)
        {
            var item = items[i];
            if (!item.IsHomePage && string.IsNullOrWhiteSpace(item.Path)) continue;
            if (i == index) mappedIndex = _historyStack.Count;
            _historyStack.Add(new NavigationHistoryEntry
            {
                Path = item.IsHomePage ? string.Empty : item.Path,
                IsHomePage = item.IsHomePage,
                SelectedEntryPath = item.SelectedEntryPath,
                SelectedEntryViewportY = item.SelectedEntryViewportY,
                SelectedEntryScrollOffsetY = item.SelectedEntryScrollOffsetY
            });
        }
        _historyIndex = _historyStack.Count == 0
            ? -1
            : mappedIndex >= 0
                ? mappedIndex
                : Math.Clamp(index, 0, _historyStack.Count - 1);
        NotifyHistoryChanged();
    }

    internal void ClearSearchSnapshots()
    {
        for (var i = 0; i < _historyStack.Count; i++)
        {
            var entry = _historyStack[i];
            if (!entry.IsSearchMode || !entry.HasSearchResultsSnapshot) continue;
            entry.SearchResults = [];
            entry.HasSearchResultsSnapshot = false;
            entry.SearchSnapshotBytes = 0;
        }
    }

    internal void ClearAllHistory()
    {
        _historyStack.Clear();
        _historyIndex = -1;
        _pathSelectedEntries.Clear();
        _localizedNames.Clear();
        NotifyHistoryChanged();
    }
    public NavigationHistoryEntry? CurrentHistoryEntry
        => _historyIndex >= 0 && _historyIndex < _historyStack.Count
            ? _historyStack[_historyIndex]
            : null;

    // Navigation mode flags - these are checked by the coordinator
    [ObservableProperty]
    private bool _isArchiveView;

    [ObservableProperty]
    private string? _currentArchivePath;

    [ObservableProperty]
    private string _currentArchiveInternalPath = "";

    [ObservableProperty]
    private bool _isAiView;

    [ObservableProperty]
    private int? _currentFaceClusterId;

    [ObservableProperty]
    private string? _currentAiContextLabel;

    [ObservableProperty]
    private bool _isSearchMode;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _isRemoteView;

    [ObservableProperty]
    private string? _currentRemoteServerId;

    [ObservableProperty]
    private bool _isSmbHostView;

    [ObservableProperty]
    private string? _currentSmbHost;

    /// <summary>被导航到的文件名称，用于加载后自动选中</summary>
    public string? PendingSelectFileName { get; set; }

    private Dictionary<string, FileTag> _tagDefinitions = new(StringComparer.OrdinalIgnoreCase);
    internal FileTag ResolveTag(FileTag tag) => _tagDefinitions.GetValueOrDefault(tag.Name, tag);
    internal void SetTagDefinitions(IEnumerable<FileTag> tags)
    {
        _tagDefinitions = tags.ToDictionary(tag => tag.Name, StringComparer.OrdinalIgnoreCase);
        if (TagPathHelper.IsTagPath(CurrentPath)) UpdateBreadcrumbs();
    }

    public NavigationViewModel(
        IFileService fileService,
        IFrequentFolderService? frequentFolderService = null,
        IFSEventsWatcher? fsEventsWatcher = null,
        IDisplayNameService? displayNameService = null)
    {
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.Navigation);
        MemoryDiagnostics.Register(this);
        _fileService = fileService;
        _frequentFolderService = frequentFolderService;
        _fsEventsWatcher = fsEventsWatcher;
        _displayNameService = displayNameService;
    }

    private string Localize(string fullPath, string fallback)
        => MacExplorer.Services.Impl.InterfaceLocationNames.Get(fullPath, _fileService.HomeDirectory)
            ?? _localizedNames.GetValueOrDefault(fullPath, fallback);

    internal void RecordDirectoryRename(string oldPath, string newPath)
    {
        _displayNameService?.RecordRename(oldPath, newPath);
        _localizedNames.Remove(oldPath);
        // Spotlight can briefly return the old display name after a rename.
        _localizedNames[newPath] = Path.GetFileName(newPath);
        TrimDictionary(_localizedNames);
    }

    public bool NeedsRefreshFromNotification(bool isArchiveView, bool isAiView)
    {
        return !isArchiveView && !isAiView && !IsSearchMode
            && !TagPathHelper.IsTagPath(CurrentPath)
            && !string.IsNullOrEmpty(CurrentPath);
    }

    [RelayCommand]
    public async Task NavigateToAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;

        // Archive sentinel paths are handled by FileListViewModel.NavigateToArchiveAsync
        if (ArchivePathHelper.IsArchivePath(path)) return;

        // AI sentinel paths are handled by FileListViewModel.HandleAiNavigationAsync
        if (AiPathHelper.IsAiPath(path)) return;

        // The coordinator validates off-thread while the destination shows its placeholder.

        if (CurrentPath == path && !IsSearchMode) return;

        // When navigating to a normal filesystem path from a special view,
        // reset the special view flags and associated state
        if (IsArchiveView || IsAiView || IsRemoteView || IsSmbHostView)
        {
            IsArchiveView = false;
            IsAiView = false;
            IsRemoteView = false;
            IsSmbHostView = false;
            CurrentArchivePath = null;
            CurrentArchiveInternalPath = "";
            CurrentFaceClusterId = null;
            CurrentAiContextLabel = null;
            CurrentRemoteServerId = null;
            CurrentSmbHost = null;
        }

        // Save selected entry for current path before navigating away
        // Coordinated with ApplyEntries restore logic
        if (!string.IsNullOrEmpty(CurrentPath))
            SaveSelectedEntryForPath(CurrentPath, null); // Will be set by coordinator if needed

        // Record history for back/forward navigation
        if (!_isNavigatingHistory)
        {
            RecordInitialHomeIfNeeded();
            // Trim forward history when navigating to a new path
            PushHistoryEntry(CreatePathHistoryEntry(path));
        }

        IsHomePage = false;
        IsSearchMode = false;
        SearchQuery = string.Empty;
        CurrentPath = path;
        UpdateBreadcrumbs(path);

        // Record folder visit for frequent folders ranking
        _ = _frequentFolderService?.RecordVisitAsync(path);
    }

    [RelayCommand]
    public async Task NavigateUpAsync(string? parentPath)
    {
        if (IsHomePage) return;
        if (parentPath != null && parentPath != CurrentPath)
            await NavigateToAsync(parentPath);
    }

    [RelayCommand]
    public Task NavigateBackAsync()
    {
        if (!CanGoBack) return Task.CompletedTask;
        _historyIndex--;
        _isNavigatingHistory = true;
        ApplyHistoryEntry(_historyStack[_historyIndex]);
        NotifyHistoryChanged();
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task NavigateForwardAsync()
    {
        if (!CanGoForward) return Task.CompletedTask;
        _historyIndex++;
        _isNavigatingHistory = true;
        ApplyHistoryEntry(_historyStack[_historyIndex]);
        NotifyHistoryChanged();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Called by coordinator after back/forward content reload is complete.
    /// </summary>
    public void EndHistoryNavigation()
    {
        _isNavigatingHistory = false;
    }

    [RelayCommand]
    public void GoHome()
    {
        var shouldRecordHistory = !_isNavigatingHistory
            && CurrentHistoryEntry?.IsHomePage != true
            && (!IsHomePage || _historyStack.Count > 0);

        SetWatchedDirectory(null);
        IsArchiveView = false;
        IsAiView = false;
        IsRemoteView = false;
        IsSearchMode = false;
        SearchQuery = string.Empty;
        CurrentArchivePath = null;
        CurrentArchiveInternalPath = "";
        CurrentFaceClusterId = null;
        CurrentAiContextLabel = null;
        CurrentRemoteServerId = null;
        IsHomePage = true;
        CurrentPath = "";
        Breadcrumbs.Clear();

        if (shouldRecordHistory)
            PushHistoryEntry(CreateHomeHistoryEntry());
    }

    internal void RecordInitialHomeIfNeeded()
    {
        if (!_isNavigatingHistory && _historyStack.Count == 0 && IsHomePage)
            PushHistoryEntry(CreateHomeHistoryEntry());
    }

    public void UpdateHistoryForSentinelPath(string sentinelPath)
    {
        if (!_isNavigatingHistory)
        {
            PushHistoryEntry(CreatePathHistoryEntry(sentinelPath));
        }
    }

    public void PushOrReplaceSearchHistory(
        string query,
        string? searchRootPath,
        bool wasHomePageBeforeSearch,
        IReadOnlyList<FileSystemEntry> searchResults)
    {
        var current = CurrentHistoryEntry;
        if (current?.IsSearchMode == true)
        {
            UpdateSearchHistoryEntry(current, query, searchRootPath, wasHomePageBeforeSearch, searchResults);
            TrimForwardHistory();
            TrimHistory();
            NotifyHistoryChanged();
            return;
        }

        if (_historyStack.Count == 0 && wasHomePageBeforeSearch)
            PushHistoryEntry(CreateHomeHistoryEntry());

        var entry = new NavigationHistoryEntry
        {
            Path = CurrentPath,
            IsHomePage = false,
            IsSearchMode = true,
            SearchQuery = query,
            SearchRootPath = searchRootPath,
            WasHomePageBeforeSearch = wasHomePageBeforeSearch
        };
        SetSearchSnapshot(entry, searchResults);
        PushHistoryEntry(entry);
    }

    public void UpdateCurrentSearchResults(IReadOnlyList<FileSystemEntry> searchResults)
    {
        if (CurrentHistoryEntry is not { IsSearchMode: true } entry) return;
        SetSearchSnapshot(entry, searchResults);
        TrimHistory();
    }

    public void SaveCurrentHistorySelection(
        string? selectedEntryPath,
        string? selectedEntryName,
        double? selectedEntryViewportY,
        double? selectedEntryScrollOffsetY)
    {
        var entry = CurrentHistoryEntry;
        if (entry == null) return;

        entry.SelectedEntryPath = selectedEntryPath;
        entry.SelectedEntryName = selectedEntryName;
        entry.SelectedEntryViewportY = selectedEntryViewportY;
        entry.SelectedEntryScrollOffsetY = selectedEntryScrollOffsetY;

        if (!entry.IsSearchMode && !string.IsNullOrEmpty(entry.Path))
            SaveSelectedEntryForPath(entry.Path, selectedEntryName);
    }

    public void RemoveCurrentSearchHistory()
    {
        if (CurrentHistoryEntry?.IsSearchMode != true) return;

        if (_historyIndex > 0)
        {
            _historyStack.RemoveAt(_historyIndex);
            _historyIndex--;
            TrimForwardHistory();
        }
        else
        {
            _historyStack.Clear();
            _historyIndex = -1;
        }

        NotifyHistoryChanged();
    }

    public string? GetSavedSelectedEntryName(string path)
    {
        return _pathSelectedEntries.TryGetValue(path, out var name) ? name : null;
    }

    public string? GetSavedSelectedEntryPath(string path)
    {
        return CurrentHistoryEntry?.SelectedEntryPath;
    }

    public void SaveSelectedEntryForPath(string path, string? entryName)
    {
        if (!string.IsNullOrEmpty(path))
        {
            _pathSelectedEntries[path] = entryName;
            TrimDictionary(_pathSelectedEntries);
        }
    }

    private static NavigationHistoryEntry CreatePathHistoryEntry(string path)
        => new() { Path = path };

    private static NavigationHistoryEntry CreateHomeHistoryEntry()
        => new() { Path = string.Empty, IsHomePage = true };

    private void PushHistoryEntry(NavigationHistoryEntry entry)
    {
        TrimForwardHistory();

        _historyStack.Add(entry);
        _historyIndex = _historyStack.Count - 1;
        TrimHistory();
        NotifyHistoryChanged();
    }

    private void TrimForwardHistory()
    {
        if (_historyIndex < _historyStack.Count - 1)
            _historyStack.RemoveRange(_historyIndex + 1, _historyStack.Count - _historyIndex - 1);
    }

    private static void UpdateSearchHistoryEntry(
        NavigationHistoryEntry entry,
        string query,
        string? searchRootPath,
        bool wasHomePageBeforeSearch,
        IReadOnlyList<FileSystemEntry> searchResults)
    {
        entry.IsHomePage = false;
        entry.IsSearchMode = true;
        entry.SearchQuery = query;
        entry.SearchRootPath = searchRootPath;
        entry.WasHomePageBeforeSearch = wasHomePageBeforeSearch;
        SetSearchSnapshot(entry, searchResults);
        entry.SelectedEntryPath = null;
        entry.SelectedEntryName = null;
        entry.SelectedEntryViewportY = null;
        entry.SelectedEntryScrollOffsetY = null;
    }

    private static void TrimDictionary<T>(Dictionary<string, T> entries)
    {
        while (entries.Count > HistoryLimit * 4) entries.Remove(entries.Keys.First());
    }

    private void TrimHistory()
    {
        if (_historyStack.Count > HistoryLimit)
        {
            var remove = _historyStack.Count - HistoryLimit;
            _historyStack.RemoveRange(0, remove);
            _historyIndex -= remove;
        }
        var snapshots = _historyStack.Where(e => e.IsSearchMode && e.HasSearchResultsSnapshot).ToList();
        var bytes = SearchSnapshotBytes;
        var evicted = 0;
        // Prefer keeping the displayed search, even while going back through old history.
        foreach (var entry in snapshots.OrderBy(e => ReferenceEquals(e, CurrentHistoryEntry)))
        {
            if (snapshots.Count - evicted <= SearchSnapshotLimit && bytes <= SearchSnapshotByteLimit) break;
            bytes -= entry.SearchSnapshotBytes;
            entry.SearchResults = [];
            entry.SearchSnapshotBytes = 0;
            entry.HasSearchResultsSnapshot = false;
            evicted++;
        }
        if (evicted > 0) MemoryDiagnostics.Record("search.history_trimmed", new SearchHistoryTrim(evicted,
                                                                                HistoryCount, bytes));
    }

    private static void SetSearchSnapshot(NavigationHistoryEntry entry, IReadOnlyList<FileSystemEntry> results)
    {
        entry.SearchResults = [];
        entry.SearchSnapshotBytes = 0;
        entry.HasSearchResultsSnapshot = false;
        if (results.Count > 500) return;
        var bytes = results.Sum(file => 256L + 2L * (file.FullPath.Length + file.Name.Length + file.Extension.Length + file.IconKey.Length
            + (file.IconUrl?.Length ?? 0) + (file.ThumbnailUrl?.Length ?? 0) + (file.VirtualFolderType?.Length ?? 0) + (file.VirtualFolderKey?.Length ?? 0)));
        if (bytes > SearchSnapshotByteLimit) return;
        // Do not retain the original item's event handlers (and through them an old UI tree).
        entry.SearchResults = results.Select(file => new FileSystemEntry
        {
            FullPath = file.FullPath, Name = file.Name, IsDirectory = file.IsDirectory, Size = file.Size,
            LastModified = file.LastModified, Created = file.Created, Extension = file.Extension,
            IsHidden = file.IsHidden, IsSymbolicLink = file.IsSymbolicLink, IsReadable = file.IsReadable, IsWritable = file.IsWritable,
            Package = file.Package, IconKey = file.IconKey, IconUrl = file.IconUrl, ThumbnailUrl = file.ThumbnailUrl,
            IsVirtual = file.IsVirtual, VirtualFolderType = file.VirtualFolderType, VirtualFolderKey = file.VirtualFolderKey,
            VirtualItemCount = file.VirtualItemCount, GitStatus = file.GitStatus, HasGitChanges = file.HasGitChanges
        }).ToArray();
        entry.SearchSnapshotBytes = bytes;
        entry.HasSearchResultsSnapshot = true;
    }

    private void ApplyHistoryEntry(NavigationHistoryEntry entry)
    {
        IsHomePage = entry.IsHomePage;
        IsSearchMode = entry.IsSearchMode;
        SearchQuery = entry.IsSearchMode ? entry.SearchQuery : string.Empty;
        CurrentPath = entry.Path;
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        OnPropertyChanged(nameof(CurrentHistoryEntry));
    }

    private void UpdateBreadcrumbs(string path)
    {
        var segments = new List<BreadcrumbSegment>();

        if (IsHomePage)
        {
            segments.Add(new BreadcrumbSegment { Name = "工作台", DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("工作台"), FullPath = VirtualPath.Home, HasDropdown = false });
        }
        else if (path == MacExplorer.Services.Impl.FileDeliveryService.StagingPath)
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("delivery.staging"), FullPath = path, HasDropdown = false });
        }
        else if (path == VirtualPath.Disks)
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("disk.title"), FullPath = path, HasDropdown = false });
        }
        else if (path == VirtualPath.Network)
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("network.title"), FullPath = path });
        }
        else if (path == VirtualPath.Git)
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("gitw.title"), FullPath = path, HasDropdown = false });
        }
        else if (path == VirtualPath.Settings)
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("ui.072"), FullPath = path, HasDropdown = false });
        }
        else if (VirtualPath.IsPluginPath(path))
        {
            segments.Add(new BreadcrumbSegment { DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("插件页面"), FullPath = path, HasDropdown = false });
        }
        else if (TagPathHelper.TryParse(CurrentPath, out var currentTag))
        {
            currentTag = ResolveTag(currentTag);
            segments.Add(new BreadcrumbSegment { Name = "标签", DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("标签"), FullPath = "", HasDropdown = false });
            segments.Add(new BreadcrumbSegment
            {
                Name = currentTag.Name,
                DisplayName = currentTag.DisplayName,
                FullPath = CurrentPath,
                HasDropdown = false
            });
        }

        else if (IsArchiveView && CurrentArchivePath != null)
        {
            var archiveDir = Path.GetDirectoryName(CurrentArchivePath) ?? _fileService.RootDirectory;
            AppendLocalBreadcrumbs(segments, archiveDir, Localize);
            var archiveName = Path.GetFileName(CurrentArchivePath);
            segments.Add(new BreadcrumbSegment
            {
                Name = archiveName,
                DisplayName = archiveName,
                FullPath = ArchivePathHelper.Build(CurrentArchivePath, ""),
                HasDropdown = true
            });
            if (!string.IsNullOrEmpty(CurrentArchiveInternalPath))
            {
                var internalParts = CurrentArchiveInternalPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var internalBuild = "";
                for (int i = 0; i < internalParts.Length; i++)
                {
                    internalBuild += (internalBuild.Length > 0 ? "/" : "") + internalParts[i];
                    segments.Add(new BreadcrumbSegment
                    {
                        Name = internalParts[i],
                        DisplayName = internalParts[i],
                        FullPath = ArchivePathHelper.Build(CurrentArchivePath, internalBuild + "/"),
                        HasDropdown = true
                    });
                }
            }
        }
        else if (IsAiView)
        {
            // Breadcrumbs updated by AiViewModel separately
            return;
        }
        else if (IsRemoteView && VirtualPath.IsRemotePath(path))
        {
            var (_, remotePath) = VirtualPath.ParseRemotePath(path);
            UpdateBreadcrumbsForRemote(remotePath);
            return;
        }
        else if (IsSmbHostView && SmbAddress.TryParseUncHost(path, out var smbHost))
        {
            var normalizedHost = SmbAddress.NormalizeUncHostPath(smbHost);
            segments.Add(new BreadcrumbSegment { Name = normalizedHost, DisplayName = normalizedHost, FullPath = normalizedHost, HasDropdown = false });
        }
        else if (string.Equals(path, _fileService.TrashDirectory, Platforms.Abstractions.PlatformPath.Comparison))
        {
            var trashFallback = OperatingSystem.IsWindows() ? "回收站" : "废纸篓";
            segments.Add(new BreadcrumbSegment { Name = trashFallback, DisplayName = Localize(_fileService.TrashDirectory, trashFallback), FullPath = path, HasDropdown = false });
        }
        else
        {
            AppendLocalBreadcrumbs(segments, path, Localize);
        }
        Breadcrumbs = new ObservableCollection<BreadcrumbSegment>(segments);
        _ = LocalizeBreadcrumbsAsync(Breadcrumbs);
    }

    private async Task LocalizeBreadcrumbsAsync(ObservableCollection<BreadcrumbSegment> breadcrumbs)
    {
        if (_displayNameService == null) return;
        var pending = breadcrumbs.Where(segment => Path.IsPathRooted(segment.FullPath)
            && !IsFixedICloudBreadcrumb(segment.FullPath)
            && !_localizedNames.ContainsKey(segment.FullPath)).ToArray();
        if (pending.Length == 0) return;
        var names = await Task.Run(() => pending.Select(segment =>
        {
            try { return _displayNameService.GetDisplayName(segment.FullPath); }
            catch { return segment.DisplayName; }
        }).ToArray());
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var i = 0; i < pending.Length; i++)
                _localizedNames[pending[i].FullPath] = string.IsNullOrWhiteSpace(names[i]) ? pending[i].DisplayName : names[i];
            TrimDictionary(_localizedNames);
            if (!ReferenceEquals(Breadcrumbs, breadcrumbs)) return;
            Breadcrumbs = new ObservableCollection<BreadcrumbSegment>(breadcrumbs.Select(segment => new BreadcrumbSegment
            {
                Name = segment.Name,
                DisplayName = IsFixedICloudBreadcrumb(segment.FullPath)
                    ? segment.DisplayName
                    : Localize(segment.FullPath, segment.DisplayName),
                FullPath = segment.FullPath,
                HasDropdown = segment.HasDropdown,
                Siblings = segment.Siblings
            }));
        });
    }

    public void UpdateBreadcrumbsForAi(string modeName, string modePath, string? contextLabel)
    {
        var segments = new List<BreadcrumbSegment>
        {
            new() { Name = "工作台", DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("工作台"), FullPath = VirtualPath.Home, HasDropdown = false },
            new() { Name = modeName, DisplayName = modeName, FullPath = modePath, HasDropdown = false }
        };
        if (contextLabel != null)
        {
            segments.Add(new BreadcrumbSegment { Name = contextLabel, DisplayName = contextLabel, FullPath = CurrentPath, HasDropdown = false });
        }
        Breadcrumbs = new ObservableCollection<BreadcrumbSegment>(segments);
    }

    public void UpdateBreadcrumbsForArchive()
    {
        UpdateBreadcrumbs(CurrentPath);
    }

    public void UpdateBreadcrumbsForSmbHost(string hostPath)
    {
        var normalized = SmbAddress.NormalizeUncHostPath(hostPath);
        Breadcrumbs = new ObservableCollection<BreadcrumbSegment>
        {
            new() { Name = normalized, DisplayName = normalized, FullPath = normalized, HasDropdown = false }
        };
    }

    public void RecordSmbHostNavigation(string hostPath)
    {
        if (!_isNavigatingHistory)
        {
            RecordInitialHomeIfNeeded();
            PushHistoryEntry(CreatePathHistoryEntry(hostPath));
        }
        CurrentPath = hostPath;
        UpdateBreadcrumbsForSmbHost(hostPath);
    }

    public void UpdateBreadcrumbsForRemote(string remotePath)
    {
        var serverId = CurrentRemoteServerId ?? "";
        var segments = new List<BreadcrumbSegment>
        {
            new() { Name = "远程服务器", DisplayName = MacExplorer.Services.Impl.LocalizationText.Get("远程服务器"), FullPath = "", HasDropdown = false }
        };

        if (string.IsNullOrEmpty(remotePath) || remotePath == "/")
        {
            segments.Add(new() { Name = "/", DisplayName = "/", FullPath = VirtualPath.BuildRemotePath(serverId, "/"), HasDropdown = true });
        }
        else
        {
            segments.Add(new() { Name = "/", DisplayName = "/", FullPath = VirtualPath.BuildRemotePath(serverId, "/"), HasDropdown = true });
            var parts = remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var buildPath = "";
            for (int i = 0; i < parts.Length; i++)
            {
                buildPath += "/" + parts[i];
                segments.Add(new BreadcrumbSegment
                {
                    Name = parts[i],
                    DisplayName = parts[i],
                    FullPath = VirtualPath.BuildRemotePath(serverId, buildPath),
                    HasDropdown = true
                });
            }
        }

        Breadcrumbs = new ObservableCollection<BreadcrumbSegment>(segments);
    }

    public void RenameTagHistory(string oldName, string? newName)
    {
        foreach (var entry in _historyStack)
        {
            if (TagPathHelper.TryParse(entry.Path, out var tag) &&
                string.Equals(tag.Name, oldName, StringComparison.OrdinalIgnoreCase))
            {
                entry.Path = newName == null ? VirtualPath.Home : TagPathHelper.Build(newName, FileTagKind.Custom);
                entry.IsHomePage = newName == null;
            }
        }
        foreach (var path in _pathSelectedEntries.Keys.ToArray())
        {
            if (!TagPathHelper.TryParse(path, out var tag) || !string.Equals(tag.Name, oldName, StringComparison.OrdinalIgnoreCase)) continue;
            var selection = _pathSelectedEntries[path];
            _pathSelectedEntries.Remove(path);
            if (newName != null) _pathSelectedEntries[TagPathHelper.Build(newName, FileTagKind.Custom)] = selection;
        }
    }

    public void UpdateBreadcrumbs()
    {
        UpdateBreadcrumbs(CurrentPath);
    }

    internal void UpdateBreadcrumbsForPath(string path)
    {
        UpdateBreadcrumbs(path);
    }

    public void ClearBreadcrumbs()
    {
        Breadcrumbs.Clear();
    }

    public void WatchCurrentDirectory()
    {
        SetWatchedDirectory(CurrentPath);
    }

    public void UnwatchCurrentDirectory(string? oldPath)
    {
        if (!string.IsNullOrEmpty(oldPath) && string.Equals(oldPath, _watchedDirectory, StringComparison.Ordinal))
            SetWatchedDirectory(null);
    }

    public void SetWatchedDirectory(string? path)
    {
        var normalized = NormalizeWatchPath(path);
        if (string.Equals(normalized, _watchedDirectory, StringComparison.Ordinal))
            return;

        if (_watchedDirectory != null)
            _fsEventsWatcher?.UnwatchDirectory(_watchedDirectory);

        _watchedDirectory = normalized;
        if (_watchedDirectory != null)
            _fsEventsWatcher?.WatchDirectory(_watchedDirectory);
    }

    private static bool IsFixedICloudBreadcrumb(string fullPath)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(fullPath)) return false;
        var cloudDocs = Platforms.MacOS.MacSandboxNative.ICloudDrivePath();
        if (string.IsNullOrWhiteSpace(cloudDocs)) return false;
        var norm = Path.TrimEndingDirectorySeparator(fullPath);
        var normCloudDocs = Path.TrimEndingDirectorySeparator(cloudDocs);
        if (string.Equals(norm, normCloudDocs, StringComparison.Ordinal)) return true;
        var mobileDocs = Path.GetDirectoryName(normCloudDocs);
        if (string.IsNullOrWhiteSpace(mobileDocs)) return false;
        var rel = Path.GetRelativePath(mobileDocs, norm);
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 && string.Equals(parts[1], "Documents", StringComparison.Ordinal);
    }

    private static bool TryAppendICloudBreadcrumbs(List<BreadcrumbSegment> segments, string localPath)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var cloudDocs = Platforms.MacOS.MacSandboxNative.ICloudDrivePath();
        if (string.IsNullOrWhiteSpace(cloudDocs)) return false;
        var normPath = Path.TrimEndingDirectorySeparator(localPath);
        var normCloudDocs = Path.TrimEndingDirectorySeparator(cloudDocs);
        var mobileDocs = Path.GetDirectoryName(normCloudDocs);
        if (string.IsNullOrWhiteSpace(mobileDocs)) return false;

        var normMobile = Path.TrimEndingDirectorySeparator(mobileDocs);
        if (!Platforms.Abstractions.PlatformPath.IsSameOrChild(normPath, normMobile))
            return false;
        if (string.Equals(normPath, normMobile, StringComparison.Ordinal))
            return false;

        var icloudLabel = MacExplorer.Services.Impl.LocalizationText.Get("sidebar.locations.icloud");
        if (string.Equals(normPath, normCloudDocs, StringComparison.Ordinal))
        {
            segments.Add(new BreadcrumbSegment { Name = icloudLabel, DisplayName = icloudLabel, FullPath = normCloudDocs, HasDropdown = false });
            return true;
        }

        if (Platforms.Abstractions.PlatformPath.IsSameOrChild(normPath, normCloudDocs))
        {
            segments.Add(new BreadcrumbSegment { Name = icloudLabel, DisplayName = icloudLabel, FullPath = normCloudDocs, HasDropdown = false });
            var sub = Path.GetRelativePath(normCloudDocs, normPath).Split('/', StringSplitOptions.RemoveEmptyEntries);
            var build = normCloudDocs;
            foreach (var part in sub)
            {
                build += "/" + part;
                segments.Add(new BreadcrumbSegment { Name = part, DisplayName = part, FullPath = build, HasDropdown = true });
            }
            return true;
        }

        var relParts = Path.GetRelativePath(normMobile, normPath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (relParts.Length >= 2 && string.Equals(relParts[1], "Documents", StringComparison.Ordinal))
        {
            segments.Add(new BreadcrumbSegment { Name = icloudLabel, DisplayName = icloudLabel, FullPath = normCloudDocs, HasDropdown = false });
            var docsPath = Path.Combine(normMobile, relParts[0], "Documents");
            var displayName = Platforms.MacOS.MacSandboxNative.ICloudContainerDisplayName(docsPath) ?? relParts[0];
            segments.Add(new BreadcrumbSegment { Name = displayName, DisplayName = displayName, FullPath = docsPath, HasDropdown = true });
            var build = docsPath;
            for (var i = 2; i < relParts.Length; i++)
            {
                build += "/" + relParts[i];
                segments.Add(new BreadcrumbSegment { Name = relParts[i], DisplayName = relParts[i], FullPath = build, HasDropdown = true });
            }
            return true;
        }

        return false;
    }

    private static void AppendLocalBreadcrumbs(List<BreadcrumbSegment> segments, string localPath, Func<string, string, string> localize)
    {
        if (string.IsNullOrWhiteSpace(localPath))
            return;

        if (TryAppendICloudBreadcrumbs(segments, localPath))
            return;

        if (!OperatingSystem.IsWindows() && localPath.StartsWith('/'))
        {
            segments.Add(new BreadcrumbSegment { Name = "/", DisplayName = localize("/", "/"), FullPath = "/", HasDropdown = true });
            if (localPath == "/")
                return;

            var parts = localPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var buildPath = "";
            foreach (var part in parts)
            {
                buildPath += "/" + part;
                segments.Add(new BreadcrumbSegment { Name = part, DisplayName = localize(buildPath, part), FullPath = buildPath, HasDropdown = true });
            }
            return;
        }

        var normalized = Platforms.Abstractions.PlatformPath.Normalize(localPath);
        if (SmbAddress.TryParseUncShareRoot(normalized, out var uncHost, out var uncShare))
        {
            var hostRoot = SmbAddress.NormalizeUncHostPath(uncHost);
            segments.Add(new BreadcrumbSegment { Name = hostRoot, DisplayName = hostRoot, FullPath = hostRoot, HasDropdown = false });
            var shareRoot = hostRoot + @"\" + uncShare;
            segments.Add(new BreadcrumbSegment { Name = uncShare, DisplayName = uncShare, FullPath = shareRoot, HasDropdown = true });

            var afterShare = normalized.Length > shareRoot.Length ? normalized[shareRoot.Length..] : string.Empty;
            var uncParts = afterShare.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            var buildUnc = shareRoot;
            foreach (var part in uncParts)
            {
                buildUnc += @"\" + part;
                segments.Add(new BreadcrumbSegment { Name = part, DisplayName = localize(buildUnc, part), FullPath = buildUnc, HasDropdown = true });
            }
            return;
        }

        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            segments.Add(new BreadcrumbSegment { Name = normalized, DisplayName = localize(normalized, normalized), FullPath = normalized, HasDropdown = true });
            return;
        }

        var rootName = root.Length > 1 ? root.TrimEnd('\\', '/') : root;
        segments.Add(new BreadcrumbSegment { Name = rootName, DisplayName = localize(root, rootName), FullPath = root, HasDropdown = true });

        var remainder = normalized.Length > root.Length ? normalized[root.Length..] : string.Empty;
        var restParts = remainder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var current = root;
        foreach (var part in restParts)
        {
            current = Path.Combine(current, part);
            segments.Add(new BreadcrumbSegment { Name = part, DisplayName = localize(current, part), FullPath = current, HasDropdown = true });
        }
    }

    private static string? NormalizeWatchPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return null;

        return Platforms.Abstractions.PlatformPath.Normalize(path);
    }

    public bool IsInTrash => string.Equals(CurrentPath, _fileService.TrashDirectory, Platforms.Abstractions.PlatformPath.Comparison);
}
