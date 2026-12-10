using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.ViewModels;

public partial class PinnedFoldersViewModel : ObservableObject, IDisposable
{
    private readonly IPinnedFolderService? _pinnedFolderService;
    private readonly IRatingService? _ratingService;
    private readonly ISettingsService? _settingsService;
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
        if (_settingsService != null) _settingsService.SettingChanged += OnCollapseSettingChanged;
        if (_pinnedFolderService != null) _pinnedFolderService.Changed += OnPinsChanged;
    }

    // ── Pinned Folders ──────────────────────────────────────────────

    public async Task LoadPinnedFoldersAsync()
    {
        if (_disposed || _pinnedFolderService == null) return;
        var version = Interlocked.Increment(ref _loadVersion);
        var pins = await _pinnedFolderService.GetAllAsync();
        var groups = await _pinnedFolderService.GetGroupsAsync();
        var hideDotFolders = _settingsService?.Get<bool>("HideDotFolders", true) ?? true;
        var canExpandByPath = await Task.Run(() =>
        {
            var map = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var pin in pins)
            {
                if (map.ContainsKey(pin.FolderPath)) continue;
                map[pin.FolderPath] = pin.FolderPath.StartsWith("/Volumes/", StringComparison.Ordinal)
                    ? true
                    : SidebarFolderTreeNode.HasAnySubdirectory(pin.FolderPath, hideDotFolders);
            }
            return map;
        });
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
                        if (!existing.HasLoadedChildren && !existing.IsExpanded && !existing.IsLoading
                            && canExpandByPath.TryGetValue(pin.FolderPath, out var existingCanExpand))
                        {
                            existing.CanExpand = existingCanExpand;
                        }
                        resolvedPins.Add(existing);
                        continue;
                    }
                    if (existing.HasLoadedChildren || existing.IsExpanded)
                        pin.CopyTreeStateFrom(existing);
                }
                if (!pin.HasLoadedChildren && !pin.IsExpanded
                    && canExpandByPath.TryGetValue(pin.FolderPath, out var canExpand))
                {
                    pin.CanExpand = canExpand;
                }
                resolvedPins.Add(pin);
            }
            AllPinnedFolders = resolvedPins;
            PinnedFolders = new ObservableCollection<PinnedFolder>(resolvedPins.Where(pin => pin.GroupId == 0));
            var previous = CustomGroups.ToDictionary(group => group.Id);
            CustomGroups = groups.Select(group => new PinnedFolderGroup
            {
                Id = group.Id,
                Name = group.Name,
                SortOrder = group.SortOrder,
                Folders = resolvedPins.Where(pin => pin.GroupId == group.Id).ToArray(),
                IsCollapsed = _settingsService?.Get(CollapsedSettingPrefix + group.Id, false)
                    ?? previous.GetValueOrDefault(group.Id)?.IsCollapsed ?? false
            }).ToArray();
            LoadError = null;
        });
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
