using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private IDirectoryPreferencesService? _directoryPreferences;
    private DirectoryPreferences? _directoryDefaults;
    private bool _restoringDirectoryPreferences;
    private (string Path, FolderTabViewState? ViewState, DirectoryPreferences? Preferences)? _pendingTabViewState;
    private string? _restoredPreferencePath;
    internal void UseDirectoryPreferences(IDirectoryPreferencesService service)
    {
        _directoryPreferences = service;
        _sortFilter.DirectoryScoped = _columnLayoutService.DirectoryScoped = true;
        var suppressPersistence = _sortFilter.SuppressSettingsPersistence;
        _sortFilter.SuppressSettingsPersistence = true;
        _restoringDirectoryPreferences = true;
        try
        {
            _sortFilter.ViewMode = ViewMode.List;
            _sortFilter.GroupField = GroupField.None;
            _gridLayoutStyle = Models.GridLayoutStyle.Standard;
            _gridDensity = Models.GridDensity.UltraCompact;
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
        _directoryDefaults = CaptureDirectoryPreferences();
        _columnLayoutService.Committed += SaveDirectoryPreferences;
    }
    internal DirectoryPreferences CaptureDirectoryPreferences()
    {
        var widths = _columnLayoutService.PreferredWidths;
        return new(SortField, SortAscending, SortPriority, ColumnFilters,
            [widths.Name, widths.Modified, widths.Size, widths.Type], IsPreviewPaneVisible, IsMetadataPanelVisible, IsInfoPanelVisible,
            _columnLayoutService.HiddenColumns, _columnLayoutService.ResizedColumnsOverride, ViewMode, GroupField,
            GridLayoutStyle == Models.GridLayoutStyle.Standard ? null : GridLayoutStyle,
            GridLayoutStyle == Models.GridLayoutStyle.Standard && GridDensity == Models.GridDensity.UltraCompact ? null : GridDensity);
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
        try { await _directoryPreferences!.SaveAsync(path, snapshot); }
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
        var viewState = pending?.ViewState;
        var preserveLegacyView = viewState == null && pending?.Preferences != null;
        var state = viewState?.Preferences ?? explicitState ?? pending?.Preferences
            ?? (_directoryPreferences == null ? null : await _directoryPreferences.ReadAsync(normalizedPath)) ?? _directoryDefaults;
        if (!string.Equals(DirectoryPreferencesPath.Normalize(CurrentPath), normalizedPath, StringComparison.Ordinal) || state == null || _disposed) return;
        _restoredPreferencePath = normalizedPath;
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
            ApplyGlobalFoldersFirstOverride();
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
