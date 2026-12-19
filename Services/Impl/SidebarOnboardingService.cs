using MacExplorer.ViewModels;

namespace MacExplorer.Services.Impl;

public sealed record StartupDatabaseState(bool ExistedBeforeStartup);

public enum SidebarOnboardingPreset
{
    Recommended,
    Minimal,
    Full
}

/// <summary>
/// Controls first-run sidebar onboarding visibility and applies quick-start sidebar presets.
/// </summary>
public static class SidebarOnboardingService
{
    private static int _databaseExistedBeforeInit;
    private static int _settingsCountBeforeOnboarding;
    private static bool _startupStateCaptured;

    public static void CaptureStartupState(bool databaseExistedBeforeInit, int existingSettingsCount)
    {
        _databaseExistedBeforeInit = databaseExistedBeforeInit ? 1 : 0;
        _settingsCountBeforeOnboarding = existingSettingsCount;
        _startupStateCaptured = true;
    }

    public static bool ShouldShowOnStartup(ISettingsService? settings)
    {
        if (settings == null || !_startupStateCaptured) return false;
        return ShouldShowOnStartup(
            _databaseExistedBeforeInit == 1,
            _settingsCountBeforeOnboarding,
            settings);
    }

    public static bool ShouldShowOnStartup(
        bool databaseFileExistedBeforeInit,
        int existingSettingsCount,
        ISettingsService settings)
        => ShouldShowOnStartup(databaseFileExistedBeforeInit, existingSettingsCount, settings, RuntimePaths.TestRoot != null);

    internal static bool ShouldShowOnStartup(
        bool databaseFileExistedBeforeInit,
        int existingSettingsCount,
        ISettingsService settings,
        bool isTestEnvironment)
    {
        if (isTestEnvironment)
            return false;

        var rawCompleted = settings.Get(FileListViewModel.SidebarOnboardingCompletedSettingKey);
        if (rawCompleted != null)
            return !settings.Get(FileListViewModel.SidebarOnboardingCompletedSettingKey, false);

        // Existing users upgrading with persisted settings should never be interrupted.
        if (databaseFileExistedBeforeInit && existingSettingsCount > 0)
        {
            settings.Set(FileListViewModel.SidebarOnboardingCompletedSettingKey, true);
            return false;
        }

        return true;
    }

    public static void MarkCompleted(ISettingsService settings)
        => settings.Set(FileListViewModel.SidebarOnboardingCompletedSettingKey, true);

    public static void ApplyPreset(
        SidebarOnboardingPreset preset,
        ISettingsService settings,
        FileListViewModel? viewModel = null)
    {
        var aiSupported = AiViewModel.IsSupportedOnCurrentPlatform;
        var isMac = !OperatingSystem.IsWindows();

        switch (preset)
        {
            case SidebarOnboardingPreset.Minimal:
                settings.Set("sidebar_show_username", false);
                settings.Set("sidebar_show_desktop", true);
                settings.Set("sidebar_show_documents", true);
                settings.Set("sidebar_show_downloads", true);
                settings.Set("sidebar_show_pictures", false);
                settings.Set("sidebar_show_music", false);
                settings.Set(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
                settings.Set("sidebar_show_macintosh_hd", true);
                settings.Set(FileListViewModel.SidebarShowNetworkSettingKey, false);
                settings.Set("sidebar_show_applications", false);
                settings.Set("sidebar_show_trash", true);
                settings.Set("sidebar_show_git_workspace", false);
                settings.Set(FileListViewModel.SidebarShowMountsSectionSettingKey, false);
                settings.Set("sidebar_show_ai_people", false);
                settings.Set("sidebar_show_ai_categories", false);
                settings.Set("sidebar_show_ai_locations", false);
                settings.Set("sidebar_show_ai_dates", false);
                settings.Set("sidebar_show_ai_text_search", false);
                settings.Set("sidebar_show_folder_tree_expand_button", false);
                break;

            case SidebarOnboardingPreset.Full:
                settings.Set("sidebar_show_username", true);
                settings.Set("sidebar_show_desktop", true);
                settings.Set("sidebar_show_documents", true);
                settings.Set("sidebar_show_downloads", true);
                settings.Set("sidebar_show_pictures", true);
                settings.Set("sidebar_show_music", true);
                settings.Set(FileListViewModel.SidebarShowRecentFilesSettingKey, true);
                settings.Set("sidebar_show_macintosh_hd", true);
                settings.Set(FileListViewModel.SidebarShowNetworkSettingKey, true);
                settings.Set("sidebar_show_applications", isMac);
                settings.Set("sidebar_show_trash", true);
                settings.Set("sidebar_show_git_workspace", true);
                settings.Set(FileListViewModel.SidebarShowMountsSectionSettingKey, true);
                settings.Set("sidebar_show_ai_people", aiSupported);
                settings.Set("sidebar_show_ai_categories", aiSupported);
                settings.Set("sidebar_show_ai_locations", aiSupported);
                settings.Set("sidebar_show_ai_dates", aiSupported);
                settings.Set("sidebar_show_ai_text_search", aiSupported);
                settings.Set("sidebar_show_folder_tree_expand_button", true);
                settings.Set(FileListViewModel.SidebarHiddenVolumesSettingKey, "");
                break;

            default: // Recommended
                settings.Set("sidebar_show_username", true);
                settings.Set("sidebar_show_desktop", true);
                settings.Set("sidebar_show_documents", true);
                settings.Set("sidebar_show_downloads", true);
                settings.Set("sidebar_show_pictures", true);
                settings.Set("sidebar_show_music", true);
                settings.Set(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
                settings.Set("sidebar_show_macintosh_hd", true);
                settings.Set(FileListViewModel.SidebarShowNetworkSettingKey, true);
                settings.Set("sidebar_show_applications", isMac);
                settings.Set("sidebar_show_trash", true);
                settings.Set("sidebar_show_git_workspace", true);
                settings.Set(FileListViewModel.SidebarShowMountsSectionSettingKey, true);
                settings.Set("sidebar_show_ai_people", false);
                settings.Set("sidebar_show_ai_categories", false);
                settings.Set("sidebar_show_ai_locations", false);
                settings.Set("sidebar_show_ai_dates", false);
                settings.Set("sidebar_show_ai_text_search", false);
                settings.Set("sidebar_show_folder_tree_expand_button", true);
                settings.Set(FileListViewModel.SidebarHiddenVolumesSettingKey, "");
                break;
        }

        if (viewModel != null)
        {
            viewModel.LoadSidebarItemOrdersAndFilters();
            viewModel.LoadSidebarVisibility();
            viewModel.NotifySidebarVisibilityChanged();
        }
    }
}
