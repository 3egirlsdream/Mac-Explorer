using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private IDirectoryPreferencesService? _directoryPreferences;
    private DirectoryPreferences? _directoryDefaults;
    private bool _restoringDirectoryPreferences;
    private bool _syncingGlobalDirectoryDefaults;
    private (string Path, FolderTabViewState? ViewState, DirectoryPreferences? Preferences)? _pendingTabViewState;
    private string? _restoredPreferencePath;

    private DirectoryDefaults ReadGlobalDirectoryDefaults() => DirectoryDefaultsSettings.Read(_settingsService);

    private static DirectoryPreferences BuildDirectoryDefaults(DirectoryDefaults global) => new(
        global.SortField,
        global.SortAscending,
        global.SortPriority,
        Models.FileListFilterState.Empty,
        [FileListColumnLayoutService.Defaults.Name, FileListColumnLayoutService.Defaults.Modified,
         FileListColumnLayoutService.Defaults.Size, FileListColumnLayoutService.Defaults.Type],
        false, false, false,
        FileListColumns.None,
        FileListColumns.None,
        global.ViewMode,
        global.GroupField,
        global.GridLayoutStyle,
        global.GridDensity);

    private static DirectoryPreferences ApplyGlobalDefaults(DirectoryPreferences target, DirectoryDefaults global) =>
        target with
        {
            Sort = global.SortField,
            Ascending = global.SortAscending,
            Priority = global.SortPriority,
            ViewMode = global.ViewMode,
            GroupField = global.GroupField,
            GridLayoutStyle = global.GridLayoutStyle,
            GridDensity = global.GridDensity
        };

    internal void UseDirectoryPreferences(IDirectoryPreferencesService service)
    {
        _directoryPreferences = service;
        _sortFilter.DirectoryScoped = _columnLayoutService.DirectoryScoped = true;
        var global = ReadGlobalDirectoryDefaults();
        var suppressPersistence = _sortFilter.SuppressSettingsPersistence;
        _sortFilter.SuppressSettingsPersistence = true;
        _restoringDirectoryPreferences = true;
        try
        {
            _sortFilter.ViewMode = global.ViewMode;
            _sortFilter.GroupField = global.GroupField;
            _sortFilter.SortField = global.SortField;
            _sortFilter.SortAscending = global.SortAscending;
            _sortFilter.SortPriority = global.SortPriority;
            _gridLayoutStyle = global.GridLayoutStyle;
            _gridDensity = global.GridDensity;
            _columnLayoutService.Restore(
                [FileListColumnLayoutService.Defaults.Name, FileListColumnLayoutService.Defaults.Modified,
                 FileListColumnLayoutService.Defaults.Size, FileListColumnLayoutService.Defaults.Type],
                FileListColumns.None,
                FileListColumns.None);
        }
        finally
        {
            _restoringDirectoryPreferences = false;
            _sortFilter.SuppressSettingsPersistence = suppressPersistence;
        }
        _directoryDefaults = BuildDirectoryDefaults(global);
        _columnLayoutService.Committed += SaveDirectoryPreferences;
    }
    internal DirectoryPreferences CaptureDirectoryPreferences()
    {
        var widths = _columnLayoutService.PreferredWidths;
        var global = ReadGlobalDirectoryDefaults();
        var saveGridLayout = GridLayoutStyle == Models.GridLayoutStyle.Standard && global.GridLayoutStyle == Models.GridLayoutStyle.Standard
            ? (Models.GridLayoutStyle?)null
            : GridLayoutStyle;
        var saveGridDensity = saveGridLayout == null
            && GridDensity == Models.GridDensity.UltraCompact
            && global.GridDensity == Models.GridDensity.UltraCompact
            ? (Models.GridDensity?)null
            : GridDensity;
        return new(SortField, SortAscending, SortPriority, ColumnFilters,
            [widths.Name, widths.Modified, widths.Size, widths.Type], IsPreviewPaneVisible, IsMetadataPanelVisible, IsInfoPanelVisible,
            _columnLayoutService.HiddenColumns, _columnLayoutService.ResizedColumnsOverride, ViewMode, GroupField,
            saveGridLayout, saveGridDensity);
    }
    internal bool TrySyncGlobalDirectoryDefault(string propertyName)
    {
        if (_directoryPreferences == null || _restoringDirectoryPreferences || _pendingTabViewState != null || _disposed)
            return false;
        if (_settingsService == null || !DirectoryDefaultsSettings.IsOverrideLocal(_settingsService))
            return false;
        if (!IsPreferenceDirectory(CurrentPath) || IsSearchMode)
            return false;
        var normalizedPath = DirectoryPreferencesPath.Normalize(CurrentPath);
        if (!string.Equals(_restoredPreferencePath, normalizedPath, StringComparison.Ordinal))
            return false;

        _syncingGlobalDirectoryDefaults = true;
        try
        {
            switch (propertyName)
            {
                case nameof(SortFilterViewModel.ViewMode):
                    DirectoryDefaultsSettings.SetViewMode(_settingsService, ViewMode);
                    break;
                case nameof(SortFilterViewModel.GroupField):
                    DirectoryDefaultsSettings.SetGroupField(_settingsService, GroupField);
                    break;
                case nameof(SortFilterViewModel.SortField):
                    DirectoryDefaultsSettings.SetSortField(_settingsService, SortField);
                    break;
                case nameof(SortFilterViewModel.SortAscending):
                    DirectoryDefaultsSettings.SetSortAscending(_settingsService, SortAscending);
                    break;
                case nameof(SortFilterViewModel.SortPriority):
                    DirectoryDefaultsSettings.SetSortPriority(_settingsService, SortPriority);
                    break;
                case nameof(GridLayoutStyle):
                    DirectoryDefaultsSettings.SetGridLayoutStyle(_settingsService, GridLayoutStyle);
                    break;
                case nameof(GridDensity):
                    DirectoryDefaultsSettings.SetGridDensity(_settingsService, GridDensity);
                    break;
                default:
                    return false;
            }
            _directoryDefaults = BuildDirectoryDefaults(ReadGlobalDirectoryDefaults());
            if (_navigation.CurrentHistoryEntry is { } history
                && string.Equals(DirectoryPreferencesPath.Normalize(history.Path), normalizedPath, StringComparison.Ordinal))
                history.Preferences = CaptureDirectoryPreferences();
        }
        finally
        {
            _syncingGlobalDirectoryDefaults = false;
        }
        return true;
    }
    internal void HandleGlobalDirectoryDefaultSettingChanged()
    {
        if (_disposed || _syncingGlobalDirectoryDefaults || _directoryPreferences == null)
            return;
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            _ = ApplyGlobalDirectoryDefaultUpdateAsync();
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && !_syncingGlobalDirectoryDefaults)
                    _ = ApplyGlobalDirectoryDefaultUpdateAsync();
            });
    }
    private async Task ApplyGlobalDirectoryDefaultUpdateAsync()
    {
        if (_disposed || _directoryPreferences == null) return;
        var global = ReadGlobalDirectoryDefaults();
        _directoryDefaults = BuildDirectoryDefaults(global);

        if (!IsPreferenceDirectory(CurrentPath) || IsSearchMode || _pendingTabViewState != null)
            return;

        var normalizedPath = DirectoryPreferencesPath.Normalize(CurrentPath);
        DirectoryPreferences? local = null;
        if (!global.OverrideLocal)
        {
            try { local = await _directoryPreferences.ReadAsync(normalizedPath); }
            catch (Exception ex) { _logger?.LogWarning(ex, "Unable to read directory preferences"); }
            if (_disposed || !string.Equals(DirectoryPreferencesPath.Normalize(CurrentPath), normalizedPath, StringComparison.Ordinal))
                return;
            global = ReadGlobalDirectoryDefaults();
            _directoryDefaults = BuildDirectoryDefaults(global);
        }

        var currentSnapshot = CaptureDirectoryPreferences();
        DirectoryPreferences target;
        if (global.OverrideLocal)
        {
            target = ApplyGlobalDefaults(currentSnapshot, global);
        }
        else if (local != null)
        {
            target = currentSnapshot with
            {
                ViewMode = local.ViewMode ?? global.ViewMode,
                GroupField = local.GroupField ?? global.GroupField,
                Sort = Enum.IsDefined(local.Sort) ? local.Sort : global.SortField,
                Ascending = local.Ascending,
                Priority = Enum.IsDefined(local.Priority) ? local.Priority : global.SortPriority,
                GridLayoutStyle = local.GridLayoutStyle ?? global.GridLayoutStyle,
                GridDensity = local.GridDensity ?? global.GridDensity
            };
        }
        else
        {
            target = ApplyGlobalDefaults(currentSnapshot, global);
        }

        var sortOrGroupChanged = target.Sort != SortField
            || target.Ascending != SortAscending
            || target.Priority != SortPriority
            || (target.GroupField ?? global.GroupField) != GroupField;

        ApplyDirectoryPreferences(target);

        if (_navigation.CurrentHistoryEntry is { } history
            && string.Equals(DirectoryPreferencesPath.Normalize(history.Path), normalizedPath, StringComparison.Ordinal))
            history.Preferences = CaptureDirectoryPreferences();

        if (sortOrGroupChanged && !_isHibernated)
        {
            BeginTreeQueryChange();
            BeginColumnQueryChange();
            _sortFilter.ApplySortAndGroup(sortedEntries => Entries = sortedEntries);
            _ = ReprojectTreeBranchesAsync();
            _ = ReprojectColumnsAsync();
        }
    }
    internal FolderTabViewState CaptureTabViewState()
    {
        if (_pendingTabViewState is { } pending
            && string.Equals(DirectoryPreferencesPath.Normalize(pending.Path), DirectoryPreferencesPath.Normalize(CurrentPath), StringComparison.Ordinal))
            return pending.ViewState ?? new(ViewMode, GroupField, pending.Preferences ?? CaptureDirectoryPreferences());
        return new(ViewMode, GroupField, CaptureDirectoryPreferences());
    }
    internal void PrepareTabViewState(string path, FolderTabViewState? viewState, DirectoryPreferences? preferences = null)
        => _pendingTabViewState = (path, viewState, preferences);
    private static bool IsPreferenceDirectory(string path) => Path.IsPathFullyQualified(path) || VirtualPath.IsRemotePath(path);
    private void ResetColumnLayoutForNonDirectoryView()
    {
        if (_directoryPreferences == null || _directoryDefaults == null || _restoringDirectoryPreferences)
            return;
        _restoringDirectoryPreferences = true;
        try
        {
            _columnLayoutService.Restore(
                _directoryDefaults.Columns,
                _directoryDefaults.HiddenColumns,
                _directoryDefaults.ResizedColumns);
        }
        finally
        {
            _restoringDirectoryPreferences = false;
        }
    }
    private void SaveDirectoryPreferences()
    {
        if (_directoryPreferences == null || _restoringDirectoryPreferences || _pendingTabViewState != null || _disposed || !IsPreferenceDirectory(CurrentPath) || IsSearchMode) return;
        var normalizedPath = DirectoryPreferencesPath.Normalize(CurrentPath);
        if (!string.Equals(_restoredPreferencePath, normalizedPath, StringComparison.Ordinal)) return;
        var snapshot = CaptureDirectoryPreferences();
        if (_navigation.CurrentHistoryEntry is { } history
            && string.Equals(DirectoryPreferencesPath.Normalize(history.Path), normalizedPath, StringComparison.Ordinal))
            history.Preferences = snapshot;
        _ = SaveDirectoryPreferencesAsync(normalizedPath, snapshot);
    }
    private async Task SaveDirectoryPreferencesAsync(string path, DirectoryPreferences snapshot)
    {
        try
        {
            var toSave = snapshot;
            if (DirectoryDefaultsSettings.IsOverrideLocal(_settingsService))
            {
                var existing = await _directoryPreferences!.ReadAsync(path);
                if (existing != null)
                {
                    toSave = snapshot with
                    {
                        Sort = existing.Sort,
                        Ascending = existing.Ascending,
                        Priority = existing.Priority,
                        ViewMode = existing.ViewMode,
                        GroupField = existing.GroupField,
                        GridLayoutStyle = existing.GridLayoutStyle,
                        GridDensity = existing.GridDensity
                    };
                }
            }
            await _directoryPreferences!.SaveAsync(path, toSave);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Unable to save directory preferences"); }
    }
    private async Task RestoreDirectoryPreferencesAsync(string path, DirectoryPreferences? explicitState = null)
    {
        if (!IsPreferenceDirectory(path) || (_directoryPreferences == null && _pendingTabViewState == null)) return;
        var normalizedPath = DirectoryPreferencesPath.Normalize(path);
        var pending = _pendingTabViewState;
        _pendingTabViewState = null;
        if (pending == null || !string.Equals(DirectoryPreferencesPath.Normalize(pending.Value.Path), normalizedPath, StringComparison.Ordinal))
            pending = null;
        if (explicitState == null && pending == null && string.Equals(_restoredPreferencePath, normalizedPath, StringComparison.Ordinal)) return;
        var global = ReadGlobalDirectoryDefaults();
        _directoryDefaults = BuildDirectoryDefaults(global);
        var viewState = pending?.ViewState;
        var preserveLegacyView = viewState == null && pending?.Preferences != null;
        var state = viewState?.Preferences ?? explicitState ?? pending?.Preferences
            ?? (_directoryPreferences == null ? null : await _directoryPreferences.ReadAsync(normalizedPath)) ?? _directoryDefaults;
        if (!string.Equals(DirectoryPreferencesPath.Normalize(CurrentPath), normalizedPath, StringComparison.Ordinal) || state == null || _disposed) return;
        _restoredPreferencePath = normalizedPath;
        if (global.OverrideLocal)
        {
            state = ApplyGlobalDefaults(state, global);
            viewState = null;
            preserveLegacyView = false;
        }
        ApplyDirectoryPreferences(state, viewState, preserveLegacyView);
    }
    private void ApplyDirectoryPreferences(DirectoryPreferences state, FolderTabViewState? viewState = null, bool preserveLegacyView = false)
    {
        var previousViewMode = ViewMode;
        var previousGridLayoutStyle = GridLayoutStyle;
        var previousGridDensity = GridDensity;
        var suppressPersistence = _sortFilter.SuppressSettingsPersistence;
        _sortFilter.SuppressSettingsPersistence = true;
        _restoringDirectoryPreferences = true;
        try
        {
            if (viewState != null)
            {
                if (Enum.IsDefined(viewState.ViewMode)) _sortFilter.ViewMode = viewState.ViewMode;
                if (Enum.IsDefined(viewState.GroupField)) _sortFilter.GroupField = viewState.GroupField;
            }
            else if (!preserveLegacyView)
            {
                var targetViewMode = state.ViewMode ?? _directoryDefaults?.ViewMode;
                if (targetViewMode is { } viewMode && Enum.IsDefined(viewMode))
                    _sortFilter.ViewMode = viewMode;
                var targetGroupField = state.GroupField ?? _directoryDefaults?.GroupField;
                if (targetGroupField is { } groupField && Enum.IsDefined(groupField))
                    _sortFilter.GroupField = groupField;
            }
            else
            {
                if (state.ViewMode is { } viewMode && Enum.IsDefined(viewMode))
                    _sortFilter.ViewMode = viewMode;
                if (state.GroupField is { } groupField && Enum.IsDefined(groupField))
                    _sortFilter.GroupField = groupField;
            }
            if (Enum.IsDefined(state.Sort)) _sortFilter.SortField = state.Sort;
            _sortFilter.SortAscending = state.Ascending;
            if (Enum.IsDefined(state.Priority)) _sortFilter.SortPriority = state.Priority;
            var targetGridLayout = state.GridLayoutStyle ?? _directoryDefaults?.GridLayoutStyle ?? Models.GridLayoutStyle.Standard;
            _gridLayoutStyle = Enum.IsDefined(targetGridLayout) ? targetGridLayout : Models.GridLayoutStyle.Standard;
            var targetGridDensity = state.GridDensity ?? _directoryDefaults?.GridDensity ?? Models.GridDensity.UltraCompact;
            _gridDensity = Enum.IsDefined(targetGridDensity) ? targetGridDensity : Models.GridDensity.UltraCompact;
            _sortFilter.ColumnFilters = state.Filters ?? Models.FileListFilterState.Empty;
            _columnLayoutService.Restore(state.Columns ?? _directoryDefaults?.Columns ?? [], state.HiddenColumns, state.ResizedColumns);
            IsPreviewPaneVisible = state.PreviewPane; IsMetadataPanelVisible = state.MetadataPanel; IsInfoPanelVisible = state.InfoPanel;
            OnPropertyChanged(nameof(ColumnFilters)); OnPropertyChanged(nameof(FileNameFilter)); OnPropertyChanged(nameof(HasFileListFilters));
        }
        finally
        {
            _restoringDirectoryPreferences = false;
            _sortFilter.SuppressSettingsPersistence = suppressPersistence;
        }
        if (GridLayoutStyle != previousGridLayoutStyle) OnPropertyChanged(nameof(GridLayoutStyle));
        if (GridDensity != previousGridDensity) OnPropertyChanged(nameof(GridDensity));
        if (ViewMode != previousViewMode)
        {
            OnTreeModeChanged();
            OnColumnModeChanged();
        }
    }
    public async Task ResetDirectoryPreferencesAsync()
    {
        if (_directoryPreferences == null || _directoryDefaults == null || !IsPreferenceDirectory(CurrentPath)) return;
        var normalizedPath = DirectoryPreferencesPath.Normalize(CurrentPath);
        await _directoryPreferences.RemoveAsync(normalizedPath);
        if (_navigation.CurrentHistoryEntry is { } history
            && string.Equals(DirectoryPreferencesPath.Normalize(history.Path), normalizedPath, StringComparison.Ordinal))
            history.Preferences = _directoryDefaults;
        ApplyDirectoryPreferences(_directoryDefaults); await RefreshAsync();
    }
}
