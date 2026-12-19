using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class PinnedFoldersViewModel : ObservableObject, IDisposable
{
    private sealed class CachedSidebarSnapshot
    {
        public required PinnedFolder[] Pins { get; init; }
        public required PinnedFolderGroup[] Groups { get; init; }
        public required Dictionary<string, bool> CanExpandByPath { get; init; }
    }

    private static readonly ConditionalWeakTable<IPinnedFolderService, CachedSidebarSnapshot> ServiceSnapshots = new();

    private readonly IPinnedFolderService? _pinnedFolderService;
    private readonly IRatingService? _ratingService;
    private readonly ISettingsService? _settingsService;
    private StartupSnapshotService? _startupSnapshot;
    private const string CollapsedSettingPrefix = "sidebar_group_collapsed_";
    [ObservableProperty] private ObservableCollection<PinnedFolder> _pinnedFolders = [];
    [ObservableProperty] private IReadOnlyList<PinnedFolder> _allPinnedFolders = [];
    [ObservableProperty] private IReadOnlyList<PinnedFolderGroup> _customGroups = [];
    [ObservableProperty] private string? _loadError;
    private int _loadVersion;
    private bool _disposed;

    public PinnedFoldersViewModel(IPinnedFolderService? pinnedFolderService = null, IRatingService? ratingService = null,
        ISettingsService? settingsService = null)
    {
        _pinnedFolderService = pinnedFolderService;
        _ratingService = ratingService;
        _settingsService = settingsService;
        SeedFromSnapshot();
        if (_settingsService != null) _settingsService.SettingChanged += OnCollapseSettingChanged;
        if (_pinnedFolderService != null) _pinnedFolderService.Changed += OnPinsChanged;
    }

    internal void UseStartupSnapshot(StartupSnapshotService? snapshotService)
    {
        _startupSnapshot = snapshotService;
        if (AllPinnedFolders.Count == 0 && CustomGroups.Count == 0)
            SeedFromSnapshot();
    }

    private void SeedFromSnapshot()
    {
        if (_pinnedFolderService != null && ServiceSnapshots.TryGetValue(_pinnedFolderService, out var snapshot))
        {
            ApplySnapshotData(snapshot.Pins, snapshot.Groups, snapshot.CanExpandByPath);
            return;
        }

        if (_startupSnapshot?.GetSnapshot() is { } persisted
            && (persisted.PinnedFolders.Length > 0 || persisted.PinnedGroups.Length > 0))
        {
            var pins = persisted.PinnedFolders.Select(p => new PinnedFolder
            {
                Id = p.Id,
                GroupId = p.GroupId,
                FolderPath = p.FolderPath,
                DisplayName = p.DisplayName,
                SortOrder = p.SortOrder
            }).ToArray();
            var groups = persisted.PinnedGroups.Select(g => new PinnedFolderGroup
            {
                Id = g.Id,
                Name = g.Name,
                SortOrder = g.SortOrder
            }).ToArray();
            var canExpand = persisted.PinnedFolders
                .GroupBy(p => p.FolderPath, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().CanExpand, StringComparer.Ordinal);
            ApplySnapshotData(pins, groups, canExpand);
        }
    }

    private void ApplySnapshotData(PinnedFolder[] pins, PinnedFolderGroup[] groups, Dictionary<string, bool> canExpandByPath)
    {
        var clonedPins = new List<PinnedFolder>(pins.Length);
        foreach (var pin in pins)
        {
            var copy = new PinnedFolder
            {
                Id = pin.Id,
                GroupId = pin.GroupId,
                FolderPath = pin.FolderPath,
                DisplayName = pin.DisplayName,
                SortOrder = pin.SortOrder,
                PinnedAt = pin.PinnedAt
            };
            if (canExpandByPath.TryGetValue(pin.FolderPath, out var canExpand))
                copy.CanExpand = canExpand;
            clonedPins.Add(copy);
        }

        AllPinnedFolders = clonedPins;
        PinnedFolders = new ObservableCollection<PinnedFolder>(clonedPins.Where(pin => pin.GroupId == 0));
        CustomGroups = groups.Select(group => new PinnedFolderGroup
        {
            Id = group.Id,
            Name = group.Name,
            SortOrder = group.SortOrder,
            Folders = clonedPins.Where(pin => pin.GroupId == group.Id).ToArray(),
            IsCollapsed = _settingsService?.Get(CollapsedSettingPrefix + group.Id, false) ?? group.IsCollapsed
        }).ToArray();
    }

    // ── Pinned Folders ──────────────────────────────────────────────

    public async Task LoadPinnedFoldersAsync()
    {
        if (_disposed || _pinnedFolderService == null) return;
        var version = Interlocked.Increment(ref _loadVersion);
        var pins = await _pinnedFolderService.GetAllAsync();
        var groups = await _pinnedFolderService.GetGroupsAsync();
        var hideDotFolders = _settingsService?.Get<bool>("HideDotFolders", true) ?? true;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || version != Volatile.Read(ref _loadVersion)) return;
            var previousPins = AllPinnedFolders
                .GroupBy(pin => (pin.GroupId, pin.FolderPath))
                .ToDictionary(group => group.Key, group => group.First());
            var resolvedPins = new List<PinnedFolder>(pins.Count);
            foreach (var pin in pins)
            {
                if (previousPins.TryGetValue((pin.GroupId, pin.FolderPath), out var existing))
                {
                    if (existing.Id == pin.Id
                        && string.Equals(existing.DisplayName, pin.DisplayName, StringComparison.Ordinal)
                        && existing.SortOrder == pin.SortOrder)
                    {
                        resolvedPins.Add(existing);
                        continue;
                    }
                    if (existing.HasLoadedChildren || existing.IsExpanded)
                        pin.CopyTreeStateFrom(existing);
                }
                resolvedPins.Add(pin);
            }
            AllPinnedFolders = resolvedPins;
            var nextRootPins = resolvedPins.Where(pin => pin.GroupId == 0).ToList();
            if (PinnedFolders.Count != nextRootPins.Count ||
                nextRootPins.Where((pin, i) => !ReferenceEquals(PinnedFolders[i], pin)).Any())
            {
                PinnedFolders = new ObservableCollection<PinnedFolder>(nextRootPins);
            }
            var previous = CustomGroups.ToDictionary(group => group.Id);
            var nextGroups = groups.Select(group => new PinnedFolderGroup
            {
                Id = group.Id,
                Name = group.Name,
                SortOrder = group.SortOrder,
                Folders = resolvedPins.Where(pin => pin.GroupId == group.Id).ToArray(),
                IsCollapsed = _settingsService?.Get(CollapsedSettingPrefix + group.Id, false)
                    ?? previous.GetValueOrDefault(group.Id)?.IsCollapsed ?? false
            }).ToArray();
            if (!CustomGroupsEqual(CustomGroups, nextGroups))
                CustomGroups = nextGroups;
            LoadError = null;
        });

        // Resolve expand chevrons after the list is already on screen; probing folders must not
        // delay pin reorder refreshes or hold up drag results.
        var paths = pins.Select(pin => pin.FolderPath).Distinct(StringComparer.Ordinal).ToArray();
        var canExpandByPath = await Task.Run(() => paths.ToDictionary(
            path => path,
            path => path.StartsWith("/Volumes/", StringComparison.Ordinal)
                || SidebarFolderTreeNode.HasAnySubdirectory(path, hideDotFolders),
            StringComparer.Ordinal));
        ServiceSnapshots.AddOrUpdate(_pinnedFolderService, new CachedSidebarSnapshot
        {
            Pins = pins.ToArray(),
            Groups = groups.ToArray(),
            CanExpandByPath = canExpandByPath
        });
        _startupSnapshot?.Update(current => current with
        {
            PinnedFolders = pins.Select(p => new SnapshotPinnedFolder(
                p.Id,
                p.GroupId,
                p.FolderPath,
                p.DisplayName,
                p.SortOrder,
                canExpandByPath.GetValueOrDefault(p.FolderPath, true))).ToArray(),
            PinnedGroups = groups.Select(g => new SnapshotPinnedGroup(g.Id, g.Name, g.SortOrder)).ToArray()
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (_disposed || version != Volatile.Read(ref _loadVersion)) return;
            foreach (var pin in AllPinnedFolders)
            {
                if (pin.HasLoadedChildren || pin.IsExpanded || pin.IsLoading) continue;
                if (canExpandByPath.TryGetValue(pin.FolderPath, out var canExpand))
                    pin.CanExpand = canExpand;
            }
        });
    }

    private static bool CustomGroupsEqual(IReadOnlyList<PinnedFolderGroup> a, IReadOnlyList<PinnedFolderGroup> b)
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            var ga = a[i];
            var gb = b[i];
            if (ga.Id != gb.Id ||
                ga.SortOrder != gb.SortOrder ||
                ga.IsCollapsed != gb.IsCollapsed ||
                !string.Equals(ga.Name, gb.Name, StringComparison.Ordinal) ||
                ga.Folders.Count != gb.Folders.Count)
                return false;
            for (int j = 0; j < ga.Folders.Count; j++)
            {
                if (!ReferenceEquals(ga.Folders[j], gb.Folders[j]))
                    return false;
            }
        }
        return true;
    }

    public void ToggleGroupCollapsed(int groupId)
    {
        var group = CustomGroups.FirstOrDefault(group => group.Id == groupId);
        if (group == null) return;
        group.IsCollapsed = !group.IsCollapsed;
        _settingsService?.Set(CollapsedSettingPrefix + group.Id, group.IsCollapsed);
    }

    private void OnCollapseSettingChanged(string key)
    {
        if (!key.StartsWith(CollapsedSettingPrefix, StringComparison.Ordinal)) return;
        void Apply()
        {
            if (_disposed || _settingsService == null) return;
            foreach (var group in CustomGroups)
                group.IsCollapsed = _settingsService.Get(CollapsedSettingPrefix + group.Id, false);
        }
        if (Dispatcher.UIThread.CheckAccess()) Apply();
        else Dispatcher.UIThread.Post(Apply);
    }

    private async void OnPinsChanged(object? sender, EventArgs e)
    {
        try { await LoadPinnedFoldersAsync(); }
        catch (Exception ex)
        {
            await Dispatcher.UIThread.InvokeAsync(() => { if (!_disposed) LoadError = ex.Message; });
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref _loadVersion);
        if (_pinnedFolderService != null) _pinnedFolderService.Changed -= OnPinsChanged;
        if (_settingsService != null) _settingsService.SettingChanged -= OnCollapseSettingChanged;
    }

    public async Task PinFolderAsync(string path, string displayName, int groupId = 0)
    {
        if (_pinnedFolderService == null) return;
        await _pinnedFolderService.PinAsync(path, displayName, groupId);
        await LoadPinnedFoldersAsync();
    }

    public async Task PinFolderAtAsync(string path, string displayName, int groupId, int? anchorId, bool afterAnchor)
    {
        if (_pinnedFolderService == null) return;
        await _pinnedFolderService.PinAtAsync(path, displayName, groupId, anchorId, afterAnchor);
        await LoadPinnedFoldersAsync();
    }

    [RelayCommand]
    public async Task UnpinFolderAsync(string path)
    {
        if (_pinnedFolderService == null) return;
        await _pinnedFolderService.UnpinAsync(path);
        await LoadPinnedFoldersAsync();
    }

    public async Task UnpinFolderAsync(string path, int groupId)
    {
        if (_pinnedFolderService == null) return;
        await _pinnedFolderService.UnpinAsync(path, groupId);
        await LoadPinnedFoldersAsync();
    }

    public async Task<bool> IsFolderPinnedAsync(string path)
    {
        if (_pinnedFolderService == null) return false;
        return await _pinnedFolderService.IsPinnedAsync(path);
    }

    public Task MovePinnedFolderAsync(PinnedFolder pin, int targetGroupId, int? anchorId, bool afterAnchor)
        => _pinnedFolderService?.MoveAsync(pin.Id, pin.GroupId, targetGroupId, anchorId, afterAnchor) ?? Task.CompletedTask;

    public Task MoveGroupAsync(int groupId, int? anchorGroupId, bool afterAnchor)
        => _pinnedFolderService?.MoveGroupAsync(groupId, anchorGroupId, afterAnchor) ?? Task.CompletedTask;

    public Task ReorderPinnedFolderAsync(string sourcePath, string targetPath)
    {
        var source = PinnedFolders.FirstOrDefault(pin => pin.FolderPath == sourcePath);
        var target = PinnedFolders.FirstOrDefault(pin => pin.FolderPath == targetPath);
        return source == null || target == null ? Task.CompletedTask
            : MovePinnedFolderAsync(source, 0, target.Id, afterAnchor: false);
    }

    // ── Star Ratings ──

    public int GetRating(string filePath)
    {
        return _ratingService?.GetRatingCached(filePath) ?? 0;
    }

    public async Task SetRatingAsync(string filePath, int rating, Action? notifyEntriesChanged = null)
    {
        if (_ratingService == null) return;
        await _ratingService.SetRatingAsync(filePath, rating);
        notifyEntriesChanged?.Invoke();
    }

}
