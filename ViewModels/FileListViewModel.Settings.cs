using System;
using System.Collections.ObjectModel;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

internal sealed record SettingsOpenRequest(
    string? PageKey,
    VersionInfo? AvailableVersion = null,
    string? PluginSubTab = null,
    string? MarketKeyword = null);

public partial class FileListViewModel
{
    private SettingsOpenRequest? _pendingSettingsRequest;

    public bool IsSettingsPage => CurrentPath == VirtualPath.Settings;
    public event Action? SettingsTargetRequested;

    internal void RequestSettingsTarget(
        string? pageKey,
        VersionInfo? availableVersion = null,
        string? pluginSubTab = null,
        string? marketKeyword = null)
    {
        _pendingSettingsRequest = new SettingsOpenRequest(pageKey, availableVersion, pluginSubTab, marketKeyword);
        SettingsTargetRequested?.Invoke();
    }

    internal SettingsOpenRequest? ConsumeSettingsRequest()
    {
        var request = _pendingSettingsRequest;
        _pendingSettingsRequest = null;
        return request;
    }

    private void NavigateToSettings()
    {
        BeginDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        _ai.Reset();
        _search.Reset();
        _navigation.IsHomePage = false;
        _navigation.IsSearchMode = false;
        _navigation.IsAiView = false;
        _navigation.IsArchiveView = false;
        _navigation.IsRemoteView = false;
        _navigation.CurrentRemoteServerId = null;
        _navigation.CurrentPath = VirtualPath.Settings;
        _navigation.Breadcrumbs = new ObservableCollection<BreadcrumbSegment>
        {
            new() { DisplayName = LocalizationText.Get("ui.072"), FullPath = VirtualPath.Settings, HasDropdown = false }
        };
        _navigation.UpdateHistoryForSentinelPath(VirtualPath.Settings);
        ApplyEntries([]);
        ClearSelection();
        IsDirectoryLoading = IsLoading = false;
        StatusText = LocalizationText.Get("ui.072");
    }
}
