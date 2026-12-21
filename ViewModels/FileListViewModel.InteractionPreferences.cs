using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    internal const string ConfirmBeforeTrashSettingKey = "confirm_before_trash";
    internal const string SelectAfterPasteSettingKey = "select_after_paste";
    internal const string DoubleClickEmptyAreaGoUpSettingKey = "double_click_empty_area_go_up";
    internal const string FolderPhotoCoverSettingKey = "folder_photo_covers";

    private bool _confirmBeforeTrash = true;
    private bool _doubleClickEmptyAreaGoUp;

    // Read the shared settings cache at the point of use. Existing tabs/windows
    // must see edits made in another tab without being recreated or reloaded.
    public bool ConfirmBeforeTrash
    {
        get => _settingsService?.Get(ConfirmBeforeTrashSettingKey, true) ?? _confirmBeforeTrash;
        set
        {
            if (ConfirmBeforeTrash == value) return;
            _confirmBeforeTrash = value;
            _settingsService?.Set(ConfirmBeforeTrashSettingKey, value);
            OnPropertyChanged();
        }
    }

    public bool DoubleClickEmptyAreaGoUp
    {
        get => _settingsService?.Get(DoubleClickEmptyAreaGoUpSettingKey, false) ?? _doubleClickEmptyAreaGoUp;
        set
        {
            if (DoubleClickEmptyAreaGoUp == value) return;
            _doubleClickEmptyAreaGoUp = value;
            _settingsService?.Set(DoubleClickEmptyAreaGoUpSettingKey, value);
            OnPropertyChanged();
        }
    }

    public bool ShowFolderPhotoCovers => _settingsService?.Get(FolderPhotoCoverSettingKey, false) ?? false;
    internal bool ShowArchiveThumbnails => _settingsService?.Get(ArchivePreferences.ShowThumbnails, true) ?? true;
    public FolderPhotoCoverStyle PhotoCoverStyle => FolderPhotoCoverStyles.Read(_settingsService);

    private void OnSettingsChanged(string key)
    {
        if (key == ArchivePreferences.ShowThumbnails && !_disposed)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) OnPropertyChanged(nameof(ShowArchiveThumbnails));
            });
            return;
        }
        if (key == "ai_analysis_enabled" && !_disposed)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                if (AiViewModel.IsSupportedOnCurrentPlatform && _settingsService?.Get(key, true) == true)
                    ResumeDocumentIndex();
                else
                    CancelDocumentIndex();
            });
            return;
        }
        if ((key.StartsWith("sidebar_show_", StringComparison.Ordinal) || key == SidebarLayoutModeSettingKey) && !_disposed)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                LoadSidebarVisibility();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) LoadSidebarVisibility(); });
            return;
        }
        if (key is "sidebar_ai_collapsed" or "sidebar_favorites_collapsed" or "sidebar_recent_files_collapsed" or "sidebar_locations_collapsed"
            or "sidebar_mounts_collapsed" or "sidebar_plugins_collapsed" or "sidebar_tags_collapsed" && !_disposed)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                SyncSidebarCollapseStatesFromSettings();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) SyncSidebarCollapseStatesFromSettings(); });
            return;
        }
        if (key == SidebarSectionOrderSettingKey && !_disposed)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                LoadSidebarSectionOrder();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) LoadSidebarSectionOrder(); });
            return;
        }
        if (key == SidebarPluginItemOrderSettingKey && !_disposed)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                SyncPluginSidebarItems();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) SyncPluginSidebarItems(); });
            return;
        }
        if (key is SidebarHiddenVolumesSettingKey or SidebarHiddenPluginItemsSettingKey
            or SidebarFavoritesItemOrderSettingKey or SidebarLocationsItemOrderSettingKey
            or SidebarAiItemOrderSettingKey && !_disposed)
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
                LoadSidebarItemOrdersAndFilters();
            else
                Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) LoadSidebarItemOrdersAndFilters(); });
            return;
        }
        if (key == "show_toolbar_tags" && !_disposed)
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) OnPropertyChanged(nameof(ShowToolbarTags)); });
            return;
        }
        if (DirectoryDefaultsSettings.IsSettingKey(key) && !_disposed)
        {
            HandleGlobalDirectoryDefaultSettingChanged();
            return;
        }
        if (key is not (FolderPhotoCoverSettingKey or FolderPhotoCoverStyles.SettingKey) || _disposed) return;
        var property = key == FolderPhotoCoverSettingKey ? nameof(ShowFolderPhotoCovers) : nameof(PhotoCoverStyle);
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            OnPropertyChanged(property);
        else
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed) OnPropertyChanged(property);
            });
    }
}
