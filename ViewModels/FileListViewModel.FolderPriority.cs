using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    internal const string GlobalFoldersFirstKey = "GlobalFoldersFirst";

    /// <summary>Global override: every directory lists folders before files regardless of its saved priority.</summary>
    public bool GlobalFoldersFirstEnabled => _settingsService?.Get(GlobalFoldersFirstKey, false) ?? false;

    internal void ApplyGlobalFoldersFirstOverride()
    {
        if (GlobalFoldersFirstEnabled && _sortFilter.SortPriority != SortPriority.Folders)
            _sortFilter.SortPriority = SortPriority.Folders;
    }

    public void SetGlobalFoldersFirst(bool enabled)
    {
        if (_settingsService == null || enabled == GlobalFoldersFirstEnabled) return;
        _settingsService.Set(GlobalFoldersFirstKey, enabled);
        OnPropertyChanged(nameof(GlobalFoldersFirstEnabled));
        if (enabled)
        {
            ApplyGlobalFoldersFirstOverride();
            return;
        }
        // Turning the global override off resumes this directory's own saved priority order.
        var path = CurrentPath;
        var preferences = _directoryPreferences;
        if (preferences == null || !IsPreferenceDirectory(path)) return;
        _ = RestoreDirectoryPriorityAsync(preferences, path);
    }

    private async Task RestoreDirectoryPriorityAsync(IDirectoryPreferencesService preferences, string path)
    {
        try
        {
            var state = await preferences.ReadAsync(DirectoryPreferencesPath.Normalize(path));
            if (state == null || !Enum.IsDefined(state.Priority) || GlobalFoldersFirstEnabled || _disposed) return;
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && !GlobalFoldersFirstEnabled && Enum.IsDefined(state.Priority))
                    _sortFilter.SortPriority = state.Priority;
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Unable to restore directory priority");
        }
    }
}
