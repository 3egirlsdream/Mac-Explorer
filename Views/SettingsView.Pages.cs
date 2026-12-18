using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private readonly HashSet<string> _initializedPages = [];
    private bool _pagesReady;

    internal static string NormalizePageKey(string key) => key switch
    {
        "send" or "version-control" => "integrations",
        "locations" => "search",
        _ => key
    };

    private LazyTabItem Page(string key)
    {
        var normalized = NormalizePageKey(key);
        return SettingsTabs.Items.OfType<LazyTabItem>().Single(p => p.PageKey == normalized);
    }

    private bool IsPageLoaded(string key) => Page(key).IsContentLoaded;

    internal void SelectPage(string key)
    {
        SettingsTabs.SelectedItem = Page(key);
        EnsureSelectedPage();
    }

    private T GetPageControl<T>(string key, string name) where T : Control
    {
        var page = Page(key);
        page.EnsureContent();
        return page.FindContentControl<T>(name)
            ?? throw new InvalidOperationException($"Missing settings control {name} in {key}.");
    }

    // Page templates have independent name scopes; searching must not materialize unopened pages.
    internal T? FindControl<T>(string name) where T : Control =>
        this.FindNameScope()?.Find<T>(name)
        ?? SettingsTabs.Items.OfType<LazyTabItem>().Select(p => p.FindContentControl<T>(name)).FirstOrDefault(c => c != null);

    private void OnSettingsPageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_pagesReady && ReferenceEquals(e.Source, SettingsTabs)) EnsureSelectedPage();
    }

    private void EnsureSelectedPage()
    {
        if (SettingsTabs.SelectedItem is not LazyTabItem page || !_initializedPages.Add(page.PageKey)) return;
        var initializing = _initializing;
        _initializing = true;
        try
        {
            page.EnsureContent();
            switch (page.PageKey)
            {
                case "general":
                    LoadSettings();
                    break;
                case "appearance":
                    _interactionStyleService.Initialize();
                    LoadInteractionStyleSettings();
                    ThemeModeCombo.SelectedIndex = _settingsService.Get("theme_mode", "system") switch { "light" => 1, "dark" => 2, _ => 0 };
                    TypographyPresetCombo.SelectedIndex = _typographyService.CurrentPreset switch { FontSizePreset.Small => 0, FontSizePreset.Large => 2, _ => 1 };
                    break;
                case "display":
                    InitializeFolderStylePicker();
                    FolderPhotoCoversToggle.IsChecked = _settingsService.Get(FileListViewModel.FolderPhotoCoverSettingKey, false);
                    FolderCoverStylePicker.SelectedIndex = (int)FolderPhotoCoverStyles.Read(_settingsService);
                    SyncFolderPhotoCoversToggleState();
                    _folderCoverPreviewsTask = LoadFolderCoverPreviewsAsync();
                    if (ViewModel != null)
                    {
                        HideSystemFilesToggle.IsChecked = ViewModel.HideSystemFiles;
                        HideDotFilesToggle.IsChecked = ViewModel.HideDotFiles;
                        HideDotFoldersToggle.IsChecked = ViewModel.HideDotFolders;
                    }
                    LoadDirectoryDefaultsSettings();
                    break;
                case "sidebar":
                    UsernameSettingLabel.Text = ViewModel?.UserName;
                    if (OperatingSystem.IsWindows())
                    {
                        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                        GetPageControl<TextBlock>("sidebar", "SidebarSystemDiskLabel").Text =
                            !string.IsNullOrWhiteSpace(ViewModel?.VolumeName)
                                ? ViewModel.VolumeName
                                : Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(sysRoot);
                        GetPageControl<Border>("sidebar", "SidebarApplicationsRow").IsVisible = false;
                        GetPageControl<TextBlock>("sidebar", "SidebarTrashLabel").Text = "回收站";
                    }
                    SidebarAiSection.IsVisible = AiViewModel.IsSupportedOnCurrentPlatform;
                    foreach (var toggle in PanelSidebar.GetLogicalDescendants().OfType<ToggleSwitch>())
                    {
                        if (toggle.Tag is not string key) continue;
                        _sidebarToggles[key] = toggle;
                        toggle.IsChecked = _settingsService.Get(key, true);
                    }
                    break;
                case "files":
                    LoadFilesSettings();
                    break;
                case "search":
                    LoadSearchLocations();
                    break;
                case "integrations":
                    FileDeliveryToggle.IsChecked = _settingsService.Get(FileDeliveryService.EnabledKey, true);
                    if (_localSendService != null)
                    {
                        LocalSendEnabledToggle.IsChecked = _localSendService.Enabled;
                        LocalSendAliasBox.Text = _localSendService.Alias;
                        LocalSendDirectoryText.Text = _localSendService.ReceiveDirectory;
                        ToolTip.SetTip(LocalSendDirectoryText, _localSendService.ReceiveDirectory);
                        UpdateLocalSendStatus();
                    }
                    ShowSidebarGitWorkspaceToggle.IsChecked = _settingsService.Get("sidebar_show_git_workspace", true);
                    _ = CheckGitAsync();
                    break;
                case "plugins":
                    break;
                case "copilot":
                    LoadCopilotSettings();
                    RefreshCopilotConsent();
                    break;
                case "shortcuts":
                    ShortcutSettingsHost.Content = new ShortcutSettingsView(ShortcutService.Resolve());
                    break;
                case "about":
                    RefreshAboutVersion();
                    PrivacyPolicyStatus.Text = PrivacyPolicy.Status;
                    SubscriptionSettings.IsVisible = DistributionChannel.IsAppStore;
                    RefreshReviewButton();
                    RefreshIssueReportPreview();
                    if (_updateState == UpdateState.Idle && _updateMonitor?.AvailableUpdate is { } availableUpdate)
                        DisplayAvailableUpdate(availableUpdate);
                    break;
            }
        }
        catch { _initializedPages.Remove(page.PageKey); throw; }
        finally { _initializing = initializing; }

        if (page.PageKey is "plugins" or "openwith")
            Dispatcher.UIThread.Post(() => _ = LoadPageDataAsync(page.PageKey), DispatcherPriority.Background);
    }

    private async Task LoadPageDataAsync(string key)
    {
        if (_updateCancellation.IsCancellationRequested || Design.IsDesignMode) return;
        try
        {
            switch (key)
            {
                case "plugins":
                    await InitializePluginsAsync();
                    break;
                case "openwith":
                    await _openWithService.RemoveUnavailableAppsAsync();
                    if (!_updateCancellation.IsCancellationRequested) await LoadOpenWithAppsAsync();
                    break;
            }
        }
        catch (OperationCanceledException) when (_updateCancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_updateCancellation.IsCancellationRequested) ShowErrorToast(ex.Message);
        }
    }
}
