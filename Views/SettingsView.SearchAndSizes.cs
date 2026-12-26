using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private bool _updatingFolderSizeSettings;
    private bool _ntfsServiceBusy;
    private bool _mxiRefreshing;
    private bool _ntfsRefreshing;
    private CancellationTokenSource? _ntfsRefreshCts;
    private bool _promptedNtfsServiceInSession;

    private int _backendRequest;
    private async void RefreshSearchBackendStatus(bool forceRefresh = false)
    {
        if (_disposed || SearchBackendTitleText == null || SearchBackendSubtitleText == null || SearchBackendDot == null)
            return;

        var statusProvider = App.Services?.GetService<ISearchBackendStatusProvider>();
        var request = ++_backendRequest;
        var info = statusProvider?.Current ??
            new ActiveSearchBackendInfo(SearchBackendKind.BuiltInSqlite, null, null, false, null, NtfsServiceState.NotSupported, false);
        try
        {
            if (OperatingSystem.IsWindows() && statusProvider != null)
            {
                info = await Task.Run(() => statusProvider.Resolve(forceRefresh: forceRefresh));
                if (_disposed || request != _backendRequest) return;
            }

            SearchBackendTitleText.Text = LocalizationText.Get("search.backend.current_title", info.DisplayName);
            SearchBackendSubtitleText.Text = info.Detail ?? info.FallbackReason ?? string.Empty;
            SearchBackendSubtitleText.IsVisible = !string.IsNullOrWhiteSpace(SearchBackendSubtitleText.Text);
            ToolTip.SetTip(SearchBackendTitleText, info.FallbackReason ?? info.Detail);

            var dotKey = info.Kind switch
            {
                SearchBackendKind.Everything => "SuccessBrush",
                SearchBackendKind.NtfsMftUsn => "SuccessBrush",
                SearchBackendKind.BuiltInSqlite when info.IsFallback => "WarningBrush",
                _ => "TextMutedBrush"
            };
            if (this.TryFindResource(dotKey, ActualThemeVariant, out var brushObj) && brushObj is IBrush brush)
                SearchBackendDot.Background = brush;

            var isWindows = OperatingSystem.IsWindows();
            var ntfsState = info.NtfsState;
            SearchBackendRefreshButton.IsVisible = isWindows;
            NtfsInstallServiceButton.IsVisible = isWindows && ntfsState == NtfsServiceState.DirectAdmin;
            NtfsStartServiceButton.IsVisible = isWindows && ntfsState == NtfsServiceState.Stopped;
            NtfsStopServiceButton.IsVisible = isWindows && ntfsState == NtfsServiceState.Running;
            NtfsUninstallServiceButton.IsVisible = isWindows && ntfsState is NtfsServiceState.Running or NtfsServiceState.Stopped;

            var enabled = !_ntfsServiceBusy;
            SearchBackendRefreshButton.IsEnabled = enabled;
            NtfsInstallServiceButton.IsEnabled = enabled;
            NtfsStartServiceButton.IsEnabled = enabled;
            NtfsStopServiceButton.IsEnabled = enabled;
            NtfsUninstallServiceButton.IsEnabled = enabled;
        }
        catch
        {
            return;
        }
    }

    private void OnRefreshSearchBackendClicked(object? sender, RoutedEventArgs e)
        => RefreshSearchBackendStatus(forceRefresh: true);

    private async Task<bool> MaybePromptNtfsServiceOnIndexEnableAsync()
    {
        if (!OperatingSystem.IsWindows() || _promptedNtfsServiceInSession || _ntfsServiceBusy)
            return false;
        var statusProvider = App.Services?.GetService<ISearchBackendStatusProvider>();
        var ntfs = App.Services?.GetService<INtfsIndexProvider>();
        if (statusProvider == null || ntfs == null)
            return false;

        ActiveSearchBackendInfo info;
        try { info = await Task.Run(() => statusProvider.Resolve(forceRefresh: true)); }
        catch { return false; }
        if (_disposed)
            return false;
        if (info.Kind == SearchBackendKind.Everything || info.Kind == SearchBackendKind.NtfsMftUsn)
            return false;
        if (info.NtfsState is not (NtfsServiceState.NotInstalled or NtfsServiceState.Stopped))
            return false;
        if (HostWindow is not { } owner)
            return false;

        _promptedNtfsServiceInSession = true;
        var isStopped = info.NtfsState == NtfsServiceState.Stopped;
        var title = LocalizationText.Get(isStopped ? "search.ntfs.prompt_start_title" : "search.ntfs.prompt_install_title");
        var message = LocalizationText.Get(isStopped ? "search.ntfs.prompt_start_message" : "search.ntfs.prompt_install_message");
        var confirmText = LocalizationText.Get(isStopped ? "search.ntfs.enable_service" : "search.ntfs.install_service");

        var dialog = new ConfirmDialog(title, message, confirmText, LocalizationText.Get("search.ntfs.prompt_use_sqlite"));
        var accepted = await dialog.ShowDialog<bool>(owner);
        if (!accepted || _disposed)
            return false;

        return await RunNtfsServiceActionAsync(
            isStopped ? ntfs.StartServiceWithUacAsync : ntfs.InstallServiceWithUacAsync,
            isStopped ? "search.ntfs.start_failed" : "search.ntfs.install_failed");
    }

    private async void OnNtfsInstallServiceClicked(object? sender, RoutedEventArgs e)
    {
        var ntfs = App.Services?.GetService<INtfsIndexProvider>();
        if (ntfs == null || HostWindow is not { } owner) return;
        var confirm = new ConfirmDialog(
            LocalizationText.Get("search.ntfs.prompt_install_title"),
            LocalizationText.Get("search.ntfs.prompt_install_message"),
            LocalizationText.Get("search.ntfs.install_service"));
        if (!await confirm.ShowDialog<bool>(owner)) return;
        await RunNtfsServiceActionAsync(ntfs.InstallServiceWithUacAsync, "search.ntfs.install_failed");
    }

    private async void OnNtfsStartServiceClicked(object? sender, RoutedEventArgs e)
    {
        var ntfs = App.Services?.GetService<INtfsIndexProvider>();
        if (ntfs == null) return;
        await RunNtfsServiceActionAsync(ntfs.StartServiceWithUacAsync, "search.ntfs.start_failed");
    }

    private async void OnNtfsStopServiceClicked(object? sender, RoutedEventArgs e)
    {
        var ntfs = App.Services?.GetService<INtfsIndexProvider>();
        if (ntfs == null) return;
        await RunNtfsServiceActionAsync(ntfs.StopServiceWithUacAsync, "search.ntfs.stop_failed");
    }

    private async void OnNtfsUninstallServiceClicked(object? sender, RoutedEventArgs e)
    {
        var ntfs = App.Services?.GetService<INtfsIndexProvider>();
        if (ntfs == null || HostWindow is not { } owner) return;
        var confirm = new ConfirmDialog(
            LocalizationText.Get("search.ntfs.prompt_uninstall_title"),
            LocalizationText.Get("search.ntfs.prompt_uninstall_message"),
            LocalizationText.Get("search.ntfs.uninstall_service"));
        if (!await confirm.ShowDialog<bool>(owner)) return;
        await RunNtfsServiceActionAsync(ntfs.UninstallServiceWithUacAsync, "search.ntfs.uninstall_failed");
    }

    private async Task<bool> RunNtfsServiceActionAsync(Func<CancellationToken, Task<bool>> action, string failKey)
    {
        if (_ntfsServiceBusy) return false;
        _ntfsServiceBusy = true;
        RefreshSearchBackendStatus();
        try
        {
            var ok = await action(CancellationToken.None);
            if (!ok && HostWindow is { } owner)
            {
                var detail = App.Services?.GetService<INtfsIndexProvider>()?.LastError ?? string.Empty;
                AppToast.ShowError(owner, LocalizationText.Get(failKey, detail));
            }
            return ok;
        }
        finally
        {
            _ntfsServiceBusy = false;
            App.Services?.GetService<ISearchBackendStatusProvider>()?.RefreshProbe();
            RefreshSearchBackendStatus(forceRefresh: true);
            if (IsPageLoaded("search"))
            {
                RefreshSearchIndexStatus();
                _ = RefreshDatabaseStorageStatusAsync();
            }
        }
    }

    private IReadOnlyList<string> ResolveNtfsIndexVolumeRoots(INtfsIndexProvider ntfs)
    {
        var drives = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddVolume(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !ntfs.SupportsVolume(candidate))
                return;
            var root = Path.GetPathRoot(candidate);
            if (!string.IsNullOrWhiteSpace(root) && seen.Add(root))
                drives.Add(root);
        }

        var configuredRoots = SearchIndexSettings.ResolveStartupRoots(_settingsService, _globalSearchScopeService, verifyDirectories: false);
        foreach (var r in configuredRoots)
            TryAddVolume(r);

        if (drives.Count == 0 || SearchIndexSettings.GetScope(_settingsService) == StartupIndexScope.Default)
        {
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                        TryAddVolume(drive.Name);
                }
            }
            catch { }
        }

        return drives;
    }

    private void CancelNtfsIndexRefresh()
    {
        var cts = Interlocked.Exchange(ref _ntfsRefreshCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private async Task RefreshNtfsIndexesFromSettingsAsync(INtfsIndexProvider ntfs)
    {
        if (_ntfsRefreshing || _disposed) return;
        var volumeRoots = ResolveNtfsIndexVolumeRoots(ntfs);
        if (volumeRoots.Count == 0) return;

        var version = _indexRequest;
        _ntfsRefreshing = true;
        CancelNtfsIndexRefresh();
        var cts = new CancellationTokenSource();
        _ntfsRefreshCts = cts;

        if (IndexNowButton != null) IndexNowButton.IsEnabled = false;
        if (StopIndexButton != null) StopIndexButton.IsVisible = true;
        if (StartupIndexStatusText != null)
        {
            StartupIndexStatusText.Text = LocalizationText.Get("search.status.ntfs_building");
            ToolTip.SetTip(StartupIndexStatusText, null);
        }

        var readyCount = 0;
        try
        {
            foreach (var root in volumeRoots)
            {
                cts.Token.ThrowIfCancellationRequested();
                if (await ntfs.BuildOrRefreshVolumeAsync(root, cts.Token))
                    readyCount++;
            }

            if ((App.Services?.GetService<SearchMemoryCoordinator>()?.ActiveSessionCount ?? 0) == 0)
                ntfs.ReleaseInMemoryCache(compactMemory: false);

            if (!_disposed && version == _indexRequest && HostWindow is { } owner)
            {
                if (readyCount > 0)
                    AppToast.ShowSuccess(owner, LocalizationText.Get("settings.search.ntfs_refreshed", readyCount));
                else
                    AppToast.ShowError(owner, ntfs.LastError ?? LocalizationText.Get("search.backend.reason.ntfs_error"));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed && HostWindow is { } owner)
                AppToast.ShowError(owner, ex.Message);
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _ntfsRefreshCts, null, cts) == cts)
                cts.Dispose();
            _ntfsRefreshing = false;
            if (!_disposed)
            {
                RefreshSearchIndexStatus();
                if (IsPageLoaded("search"))
                    _ = RefreshDatabaseStorageStatusAsync();
            }
        }
    }

    private void LoadFolderSizeSettings()
    {
        if (FolderSizeEnabledToggle == null || FolderSizePolicyCombo == null)
            return;

        _updatingFolderSizeSettings = true;
        try
        {
            var enabled = FolderSizeSettings.IsEnabled(_settingsService);
            FolderSizeEnabledToggle.IsChecked = enabled;
            FolderSizeToggleRow.Classes.Set("settings-divider", enabled);
            FolderSizePolicyRow.IsVisible = enabled;
            FolderSizeStatusRow.IsVisible = enabled;
            var policy = FolderSizeSettings.GetPolicy(_settingsService);
            FolderSizePolicyCombo.SelectedIndex = policy == FolderSizeUpdatePolicy.ManualOnly ? 1 : 0;
            RefreshFolderSizeStatus();
        }
        finally
        {
            _updatingFolderSizeSettings = false;
        }
    }

    private void OnFolderSizeEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _updatingFolderSizeSettings || FolderSizeEnabledToggle == null)
            return;
        var enabled = FolderSizeEnabledToggle.IsChecked == true;
        FolderSizeSettings.SetEnabled(_settingsService, enabled);
        FolderSizeToggleRow.Classes.Set("settings-divider", enabled);
        FolderSizePolicyRow.IsVisible = enabled;
        FolderSizeStatusRow.IsVisible = enabled;
        App.Services?.GetService<IFolderSizeService>()?.ReloadSettings();
        RefreshFolderSizeStatus();
    }

    private void OnFolderSizePolicyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _updatingFolderSizeSettings || FolderSizePolicyCombo?.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        var policy = string.Equals(tag, "manual", StringComparison.OrdinalIgnoreCase)
            ? FolderSizeUpdatePolicy.ManualOnly
            : FolderSizeUpdatePolicy.Auto;
        FolderSizeSettings.SetPolicy(_settingsService, policy);
        RefreshFolderSizeStatus();
    }

    private void OnRecalculateFolderSizeClicked(object? sender, RoutedEventArgs e)
    {
        var service = App.Services?.GetService<IFolderSizeService>();
        if (service == null || !service.IsEnabled) return;
        var currentPath = ViewModel?.CurrentPath;
        if (!string.IsNullOrWhiteSpace(currentPath))
            service.RecalculateDirectory(currentPath);
        RefreshFolderSizeStatus();
    }

    private void OnClearFolderSizeCacheClicked(object? sender, RoutedEventArgs e)
    {
        App.Services?.GetService<IFolderSizeService>()?.ClearCache();
        RefreshFolderSizeStatus();
    }

    private void RefreshFolderSizeStatus()
    {
        if (FolderSizeStatusText == null) return;
        var service = App.Services?.GetService<IFolderSizeService>();
        if (service == null || !service.IsEnabled)
        {
            FolderSizeStatusText.Text = LocalizationText.Get("settings.folder_size.status_off");
            ToolTip.SetTip(FolderSizeStatusText, null);
            return;
        }
        var stats = service.GetStats();
        if (!string.IsNullOrEmpty(stats.ActivePath))
        {
            var name = Path.GetFileName(stats.ActivePath) is { Length: > 0 } fn ? fn : stats.ActivePath;
            FolderSizeStatusText.Text = LocalizationText.Get("settings.folder_size.status_running", stats.CachedCount, stats.QueuedCount, name);
            ToolTip.SetTip(FolderSizeStatusText, stats.ActivePath);
        }
        else
        {
            FolderSizeStatusText.Text = LocalizationText.Get("settings.folder_size.status_idle", stats.CachedCount, stats.DirtyCount);
            ToolTip.SetTip(FolderSizeStatusText, null);
        }
    }
}
