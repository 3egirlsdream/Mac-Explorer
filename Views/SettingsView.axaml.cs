using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class SettingsView : UserControl, IDisposable
{
    internal sealed record SearchLocationRow(string Path, string DisplayPath);

    private readonly IPinnedFolderService? _pinnedFolderService;
    private readonly IDefaultAppService _defaultAppService;
    private readonly ISettingsService _settingsService;
    private readonly ILocalizationService _localizationService;
    private readonly bool _ownsLocalizationService;
    private readonly IThemeService _themeService;
    private readonly ITypographyService _typographyService;
    private readonly IInteractionStyleService _interactionStyleService;
    private readonly IOpenWithAppService _openWithService;
    private readonly IAppUpdateService _appUpdateService;
    private readonly AppUpdateMonitor? _updateMonitor;
    private readonly ILauncher? _launcher;
    private readonly IGlobalSearchScopeService _globalSearchScopeService;
    private readonly ILocalSendService? _localSendService;
    private readonly OptionalComponentsService _optionalComponents;
    private readonly Func<Task<string?>> _checkGitAvailability;
    private DispatcherTimer? _searchIndexTimer;
    private bool _updatingSearchIndexSettings;
    private readonly Dictionary<string, ToggleSwitch> _sidebarToggles = new(StringComparer.Ordinal);
    private List<OpenWithApp> _openWithApps = [];
    private List<AppListItem> _installedApps = [];
    private VersionInfo? _availableVersion;
    private readonly CancellationTokenSource _updateCancellation = new();
    private UpdateState _updateState = UpdateState.Idle;
    private bool _initializing = true;
    private bool _updatingInteractionStyleSettings;
    private bool _installedAppsLoaded;
    private int _installedAppsRenderVersion;
    private InteractionThemeVariant _editingInteractionTheme;
    private InteractionStyleToken _selectedInteractionToken = InteractionStyleToken.Hover;
    private Window? _attachedWindow;
    private bool _disposed;

    public Func<string, Task>? OpenDirectory { get; set; }

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;
    private Window? HostWindow => TopLevel.GetTopLevel(this) as Window;
    private IStorageProvider? HostStorageProvider => TopLevel.GetTopLevel(this)?.StorageProvider;
    private ILauncher? HostLauncher => _launcher ?? TopLevel.GetTopLevel(this)?.Launcher;

    public SettingsView()
        : this(
            App.Services.GetRequiredService<IDefaultAppService>(),
            App.Services.GetRequiredService<ISettingsService>(),
            App.Services.GetRequiredService<IThemeService>(),
            App.Services.GetRequiredService<ITypographyService>(),
            App.Services.GetRequiredService<IOpenWithAppService>(),
            App.Services.GetRequiredService<IAppUpdateService>(),
            App.Services.GetRequiredService<IInteractionStyleService>(),
            App.Services.GetRequiredService<IGlobalSearchScopeService>(),
            App.Services.GetService<ILocalSendService>(),
            App.Services.GetRequiredService<ILocalizationService>(),
            pinnedFolderService: App.Services.GetService<IPinnedFolderService>(),
            updateMonitor: App.Services.GetService<AppUpdateMonitor>())
    {
    }

    internal SettingsView(
        IDefaultAppService defaultAppService,
        ISettingsService settingsService,
        IThemeService themeService,
        ITypographyService typographyService,
        IOpenWithAppService openWithService,
        IAppUpdateService appUpdateService,
        IInteractionStyleService? interactionStyleService = null,
        IGlobalSearchScopeService? globalSearchScopeService = null,
        ILocalSendService? localSendService = null,
        ILocalizationService? localizationService = null,
        ILauncher? launcher = null,
        IPinnedFolderService? pinnedFolderService = null,
        Func<Task<string?>>? checkGitAvailability = null,
        AppUpdateMonitor? updateMonitor = null)
    {
        Styles.Add(new Assets.SettingsButtonStyles());
        _ownsLocalizationService = localizationService == null;
        _localizationService = localizationService ?? new LocalizationService(settingsService);
        InitializeComponent();
        _pinnedFolderService = pinnedFolderService;
        _defaultAppService = defaultAppService;
        _settingsService = settingsService;
        _settingsService.SettingChanged += OnFolderCoverSettingChanged;
        _settingsService.SettingChanged += OnDirectoryDefaultsSettingChanged;
        _settingsService.SettingChanged += OnSidebarConfigSettingChanged;
        _settingsService.SettingChanged += OnPluginMenuSettingChanged;
        _themeService = themeService;
        _typographyService = typographyService;
        _interactionStyleService = interactionStyleService ?? new InteractionStyleService(settingsService);
        _openWithService = openWithService;
        _appUpdateService = appUpdateService;
        _updateMonitor = updateMonitor;
        _launcher = launcher;
        _globalSearchScopeService = globalSearchScopeService ?? new GlobalSearchScopeService(settingsService);
        _localSendService = localSendService;
        _optionalComponents = App.Services?.GetService<OptionalComponentsService>()
            ?? new OptionalComponentsService();
        _checkGitAvailability = checkGitAvailability ?? GitStatusService.CheckAvailabilityAsync;
        _localizationService.LanguageChanged += RefreshLanguage;
        SettingsTabs.SelectionChanged += OnSettingsPageChanged;
        SettingsTabs.SelectedIndex = 0;
        _initializing = false;
    }

    internal void UseDialogLayout(bool isDialog) => SettingsTabs.Classes.Set("in-tab", !isDialog);

    internal void PrepareForDisplay()
    {
        _pagesReady = true;
        EnsureSelectedPage();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed) return;
        _attachedWindow = HostWindow;
        if (_attachedWindow != null)
            _attachedWindow.Activated += OnSettingsActivated;
        PrepareForDisplay();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        StopSearchIndexStatusTimer();
        if (_attachedWindow != null)
        {
            _attachedWindow.Activated -= OnSettingsActivated;
            _attachedWindow = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_disposed) return;
        if (IsPageLoaded("sidebar"))
            AttachSidebarConfigViewModel();
        else if (ViewModel == null)
            DetachSidebarConfigViewModel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopSearchIndexStatusTimer();
        if (_attachedWindow != null)
        {
            _attachedWindow.Activated -= OnSettingsActivated;
            _attachedWindow = null;
        }
        _localizationService.LanguageChanged -= RefreshLanguage;
        if (_ownsLocalizationService && _localizationService is IDisposable owned) owned.Dispose();
        _updateCancellation.Cancel();
        _settingsService.SettingChanged -= OnFolderCoverSettingChanged;
        _settingsService.SettingChanged -= OnDirectoryDefaultsSettingChanged;
        _settingsService.SettingChanged -= OnSidebarConfigSettingChanged;
        _settingsService.SettingChanged -= OnPluginMenuSettingChanged;
        DetachSidebarConfigViewModel();
        DisposePlugins();
        DisposeFolderCoverPreviews();
    }

    private void ShowErrorToast(string message)
    {
        if (HostWindow is { } window) AppToast.ShowError(window, message);
    }

    private void ShowSuccessToast(string message)
    {
        if (HostWindow is { } window) AppToast.ShowSuccess(window, message);
    }

    private void RenderDirectoryAccess()
    {
        var access = DirectoryAccess.Current;
        DirectoryAccessRows.Children.Clear();
        foreach (var path in access.AuthorizedRoots.Concat(access.UnavailableRoots).Distinct())
        {
            var label = new TextBlock
            {
                Text = path,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            label.Classes.Add("settings-label");
            ToolTip.SetTip(label, path);
            var remove = new AppButton { Content = LocalizationText.Get("移除"), Classes = { "ghost", "compact" } };
            AutomationProperties.SetName(remove, LocalizationText.Get("移除授权 {0}", path));
            remove.Click += (_, _) =>
            {
                try { access.Revoke(path); RenderDirectoryAccess(); }
                catch (Exception ex) { DirectoryAccessStatus.Text = ex.Message; }
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
            row.Children.Add(label);
            if (access.UnavailableRoots.Contains(path))
            {
                var offline = new TextBlock
                {
                    Text = LocalizationText.Get("离线或失效"),
                    Classes = { "settings-description" },
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
                };
                Grid.SetColumn(offline, 1); row.Children.Add(offline);
            }
            Grid.SetColumn(remove, 2); row.Children.Add(remove);
            DirectoryAccessRows.Children.Add(new Border { Classes = { "settings-row", "settings-divider" }, Child = row });
        }
        DirectoryAccessStatus.Text = access.RestoreError ?? (access.AuthorizedRoots.Count == 0
            ? LocalizationText.Get("选择需要浏览的文件夹；离线磁盘连接后可重试。")
            : LocalizationText.Get("授权包含所选文件夹及子目录。移除授权不会删除文件。"));
    }

    private async void OnManageSubscription(object? sender, RoutedEventArgs e)
    {
        if (Services.Subscriptions.SubscriptionAccess.Current is { } subscription)
            await subscription.ManageAsync();
    }

    private async void OnGrantDirectory(object? sender, RoutedEventArgs e)
    {
        if (HostStorageProvider is not { } storage) return;
        try
        {
            await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions { Title = LocalizationText.Get("选择允许访问的文件夹"), AllowMultiple = true });
            RenderDirectoryAccess();
        }
        catch (Exception ex) { DirectoryAccessStatus.Text = ex.Message; }
    }

    private void OnRetryDirectoryAccess(object? sender, RoutedEventArgs e)
    {
        try { DirectoryAccess.Current.RetryUnavailable(); RenderDirectoryAccess(); }
        catch (Exception ex) { DirectoryAccessStatus.Text = ex.Message; }
    }

    private void LoadSettings()
    {
        var initializing = _initializing;
        _initializing = true;
        try
        {
            RestoreFolderTabsToggle.IsChecked = _settingsService.Get(FolderTabSession.EnabledKey, false);
            var isWindows = OperatingSystem.IsWindows();
            KeepRunningBackgroundRow.IsVisible = isWindows;
            RestoreFolderTabsRow.Classes.Set("settings-divider", isWindows);
            if (isWindows)
                KeepRunningBackgroundToggle.IsChecked = _settingsService.Get(App.KeepRunningBackgroundKey, false);
            RefreshLanguageOptions();
            LoadPrivacySettings();
            if (DistributionChannel.IsAppStore)
            {
                DefaultManagerRow.IsVisible = false;
                DirectoryAccessGroup.IsVisible = true;
                RenderDirectoryAccess();
            }
            RefreshDefaultManager();
            var aiSupported = AiViewModel.IsSupportedOnCurrentPlatform;
            AiAnalysisRow.IsVisible = aiSupported;
            DefaultManagerRow.Classes.Set("settings-divider", aiSupported);
            RefreshWindowsOptionalComponents();
            if (ViewModel == null) return;
            AiAnalysisToggle.IsChecked = aiSupported && ViewModel.IsAiAnalysisEnabled;
        }
        finally { _initializing = initializing; }
    }

    private void LoadFilesSettings()
    {
        var initializing = _initializing;
        _initializing = true;
        try
        {
            LoadArchiveSettings();
            SelectAfterPasteToggle.IsChecked = _settingsService.Get(FileListViewModel.SelectAfterPasteSettingKey, true);
            FileTaskConcurrencyInput.Value = _settingsService.Get("FileTaskConcurrency", 2);
            if (ViewModel == null) return;
            ConfirmBeforeTrashToggle.IsChecked = ViewModel.ConfirmBeforeTrash;
            DoubleClickEmptyAreaGoUpToggle.IsChecked = ViewModel.DoubleClickEmptyAreaGoUp;
        }
        finally { _initializing = initializing; }
    }

    private void RefreshLanguage()
    {
        var initializing = _initializing;
        _initializing = true;
        try
        {
            if (IsPageLoaded("general"))
            {
                RefreshLanguageOptions();
                RefreshDefaultManager();
                if (DistributionChannel.IsAppStore) RenderDirectoryAccess();
            }
            if (IsPageLoaded("search"))
                _ = RefreshDatabaseStorageStatusAsync();
            if (IsPageLoaded("about"))
            {
                RefreshAboutVersion();
                PrivacyPolicyStatus.Text = PrivacyPolicy.Status;
                RefreshUpdateButtonText();
                RefreshReviewButton();
                RefreshIssueReportPreview();
            }
            if (IsPageLoaded("copilot")) RefreshCopilotConsent();
            if (IsPageLoaded("integrations"))
            {
                RefreshGitStatus();
                UpdateLocalSendStatus();
            }
            if (IsPageLoaded("plugins") && _plugins != null)
                RenderPlugins();
            if (IsPageLoaded("display"))
                SyncDefaultFolderStyleLabel();
            if (IsPageLoaded("appearance"))
                InteractionSelectedTokenText.Text = LocalizationText.Get("正在设置：{0}（{1}）", GetInteractionTokenName(_selectedInteractionToken), GetInteractionThemeName(_editingInteractionTheme));
            if (IsPageLoaded("openwith"))
            {
                RebuildConfiguredApps();
                if (_installedAppsLoaded) RebuildInstalledApps();
            }
            if (IsPageLoaded("sidebar"))
                RebuildSidebarConfigCards();
        }
        finally { _initializing = initializing; }
    }

    private async Task RefreshDatabaseStorageStatusAsync()
    {
        if (Design.IsDesignMode) return;
        var backendKind = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>()?.Current.Kind;
        var mxiActive = App.Services?.GetService<MacExplorer.Services.Search.MxiFileIndexStore>() != null
                        && MacExplorer.Services.Search.MxiIndexPolicy.IsUnifiedMxiEnabled(_settingsService);
        var fastBackendActive = mxiActive || backendKind is MacExplorer.Services.Search.SearchBackendKind.Everything
            or MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn;
        var (status, legacyCount) = await Task.Run(() => (
            DatabaseSpaceMaintenance.Inspect(RuntimePaths.DatabasePath),
            fastBackendActive ? DatabaseSpaceMaintenance.InspectDerivedFilenameCacheCount(RuntimePaths.DatabasePath) : 0L));
        if (_updateCancellation.IsCancellationRequested || !IsPageLoaded("search")) return;
        if (status is not { } s)
        {
            DatabaseStorageStatusText.Text = "";
            return;
        }
        var total = FileListStatusFormatter.FormatBytes(s.TotalBytes);
        var baseText = s.IsIncremental
            ? (s.FreeBytes >= 16L * 1024 * 1024
                ? _localizationService.Get("storage.status.incremental_reclaimable", total, FileListStatusFormatter.FormatBytes(s.FreeBytes))
                : _localizationService.Get("storage.status.incremental", total))
            : (s.FreeBytes > 0
                ? _localizationService.Get("storage.status.legacy_reclaimable", total, FileListStatusFormatter.FormatBytes(s.FreeBytes))
                : _localizationService.Get("storage.status.legacy", total));
        DatabaseStorageStatusText.Text = fastBackendActive && legacyCount > 0
            ? _localizationService.Get("storage.status.legacy_search_cache", baseText, legacyCount.ToString("N0"))
            : baseText;
    }

    private async void OnOptimizeDatabaseClick(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } owner) return;
        var dialog = new DatabaseOptimizationDialog();
        await dialog.ShowDialog(owner);
        await RefreshDatabaseStorageStatusAsync();
    }

    private void RefreshLanguageOptions()
    {
        if (LanguageCombo.ItemCount == 0)
        {
            LanguageCombo.Items.Add(new ComboBoxItem { Tag = AppLanguage.System });
            foreach (var option in _localizationService.AvailableLanguages)
            {
                var item = new ComboBoxItem { Tag = option.Id, Content = option.NativeName };
                ToolTip.SetTip(item, option.NativeName);
                LanguageCombo.Items.Add(item);
            }
        }
        ((ComboBoxItem)LanguageCombo.Items[0]!).Content = _localizationService["language.system"];
        LanguageCombo.SelectedItem = LanguageCombo.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => Equals(item.Tag, _localizationService.Language));
    }

    private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || LanguageCombo.SelectedItem is not ComboBoxItem { Tag: string tag }) return;
        _localizationService.SetLanguage(tag);
    }

    private void OnFileDeliveryChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing)
            App.Services.GetRequiredService<FileDeliveryService>().Enabled = FileDeliveryToggle.IsChecked == true;
    }

    private async void OnLocalSendEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || Design.IsDesignMode
            || Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow }
            || _localSendService == null) return;
        LocalSendEnabledToggle.IsEnabled = false;
        try
        {
            await _localSendService.SetEnabledAsync(LocalSendEnabledToggle.IsChecked == true);
            LocalSendRetryButton.IsVisible = false;
            UpdateLocalSendStatus();
        }
        catch (Exception ex)
        {
            _initializing = true;
            LocalSendEnabledToggle.IsChecked = _localSendService.Enabled;
            _initializing = false;
            LocalSendStatus.Text = ex.Message;
            LocalSendRetryButton.IsVisible = !_localSendService.Enabled;
        }
        finally { LocalSendEnabledToggle.IsEnabled = true; }
    }

    private async void OnRetryLocalSendDisable(object? sender, RoutedEventArgs e)
    {
        if (_localSendService == null) return;
        LocalSendRetryButton.IsEnabled = false;
        try
        {
            await _localSendService.SetEnabledAsync(false);
            LocalSendRetryButton.IsVisible = false;
            UpdateLocalSendStatus();
        }
        catch (Exception ex) { LocalSendStatus.Text = ex.Message; }
        finally { LocalSendRetryButton.IsEnabled = true; }
    }

    private async void OnOpenLocalSendReceiver(object? sender, RoutedEventArgs e)
    {
        if (_localSendService is not { Enabled: true } service || HostWindow is not { } owner) return;
        LocalSendReceiveButton.IsEnabled = false;
        try { await new LocalSendListeningDialog(service).ShowListeningAsync(owner); }
        catch (Exception ex) { LocalSendStatus.Text = ex.Message; }
        finally { LocalSendReceiveButton.IsEnabled = service.Enabled; }
    }

    private void UpdateLocalSendStatus()
    {
        if (_localSendService == null) return;
        LocalSendReceiveButton.IsEnabled = _localSendService.Enabled;
        LocalSendStatus.Text = _localSendService.LastError ?? "";
    }

    private void OnLocalSendAliasChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _localSendService == null) return;
        _localSendService.Alias = LocalSendAliasBox.Text ?? "";
        LocalSendAliasBox.Text = _localSendService.Alias;
    }

    private void OnLocalSendAliasKeyDown(object? sender, Avalonia.Input.KeyEventArgs e)
    {
        if (e.Key != Avalonia.Input.Key.Enter) return;
        OnLocalSendAliasChanged(sender, e);
        e.Handled = true;
    }

    private async void OnChooseLocalSendDirectory(object? sender, RoutedEventArgs e)
    {
        if (_localSendService == null || HostStorageProvider is not { } storage) return;
        var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("选择 LocalSend 接收位置"), AllowMultiple = false
        });
        if (folders.Count == 0) return;
        try
        {
            _localSendService.ReceiveDirectory = folders[0].Path.LocalPath;
            LocalSendDirectoryText.Text = _localSendService.ReceiveDirectory;
            ToolTip.SetTip(LocalSendDirectoryText, _localSendService.ReceiveDirectory);
            LocalSendStatus.Text = "";
        }
        catch (Exception ex) { LocalSendStatus.Text = ex.Message; }
    }

    private void OnFolderPhotoCoversChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing)
            _settingsService.Set(FileListViewModel.FolderPhotoCoverSettingKey, FolderPhotoCoversToggle.IsChecked == true);
    }

    private void OnFileTaskConcurrencyChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (_initializing || FileTaskConcurrencyInput.Value is not { } value) return;
        var count = Math.Clamp((int)value, 1, 4);
        if (App.Services?.GetService<IBackgroundTaskManager>() is { } manager) manager.MaxConcurrency = count;
        else _settingsService.Set("FileTaskConcurrency", count);
    }

    private void OnRestoreFolderTabsChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var enabled = RestoreFolderTabsToggle.IsChecked == true;
        _settingsService.Set(FolderTabSession.EnabledKey, enabled);
        if (!enabled) _settingsService.Set(FolderTabSession.SessionKey, "");
    }

    private void OnKeepRunningBackgroundChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var enabled = KeepRunningBackgroundToggle.IsChecked == true;
        _settingsService.Set(App.KeepRunningBackgroundKey, enabled);
        App.ApplyKeepRunningBackgroundSetting(enabled);
    }

    private void OnSelectAfterPasteChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing)
            _settingsService.Set(FileListViewModel.SelectAfterPasteSettingKey, SelectAfterPasteToggle.IsChecked == true);
    }

    private void OnConfirmBeforeTrashChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing && ViewModel != null)
            ViewModel.ConfirmBeforeTrash = ConfirmBeforeTrashToggle.IsChecked == true;
    }

    private void OnDoubleClickEmptyAreaGoUpChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing && ViewModel != null)
            ViewModel.DoubleClickEmptyAreaGoUp = DoubleClickEmptyAreaGoUpToggle.IsChecked == true;
    }

    private void LoadSearchLocations()
    {
        if (SearchLocationsList == null || DefaultSearchLocationsList == null)
            return;

        var defaultPaths = GlobalSearchScopeService.DefaultSearchFolders
            .Select(NormalizeSearchLocation)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = _globalSearchScopeService.CustomFolders
            .Select(path => new SearchLocationRow(path, FormatSearchLocation(path)))
            .ToList();
        EmptySearchLocationsPanel.IsVisible = rows.Count == 0;

        var defaultRows = rows.Where(row => defaultPaths.Contains(row.Path)).ToList();
        DefaultSearchLocationsList.ItemsSource = defaultRows;
        DefaultSearchLocationsList.IsVisible = defaultRows.Count > 0;
        var extraRows = rows.Where(row => !defaultPaths.Contains(row.Path)).ToList();
        SearchLocationsList.ItemsSource = extraRows;
        SearchLocationsList.IsVisible = extraRows.Count > 0;
        DefaultSearchLocationsList.SelectedIndex = -1;
        SearchLocationsList.SelectedIndex = -1;
        UpdateSearchLocationButtons();
    }

    private void OnSearchLocationSelectionChanged(object? sender, SelectionChangedEventArgs e) => UpdateSearchLocationButtons();

    private void UpdateSearchLocationButtons()
    {
        if (RemoveSearchLocationButton != null)
            RemoveSearchLocationButton.IsEnabled =
                (SearchLocationsList?.SelectedIndex ?? -1) >= 0
                || (DefaultSearchLocationsList?.SelectedIndex ?? -1) >= 0;
    }

    private async void OnAddSearchLocation(object? sender, RoutedEventArgs e)
    {
        if (HostStorageProvider is not { } storage) return;

        var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("添加搜索位置"),
            AllowMultiple = true
        });
        var selected = folders
            .Select(folder => folder.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray();
        if (selected.Length == 0) return;

        _globalSearchScopeService.SetCustomFolders(_globalSearchScopeService.CustomFolders.Concat(selected));
        LoadSearchLocations();
        SyncCustomSearchIndexRoots();
    }

    private void OnRemoveSearchLocation(object? sender, RoutedEventArgs e)
    {
        var selectedPath = SearchLocationsList?.SelectedItem is SearchLocationRow extraRow
            ? extraRow.Path
            : DefaultSearchLocationsList?.SelectedItem is SearchLocationRow defaultRow
                ? defaultRow.Path
                : null;
        if (string.IsNullOrWhiteSpace(selectedPath)) return;

        _globalSearchScopeService.SetCustomFolders(
            _globalSearchScopeService.CustomFolders
                .Where(path => !path.Equals(selectedPath, StringComparison.OrdinalIgnoreCase)));
        LoadSearchLocations();
        SyncCustomSearchIndexRoots();
    }

    private void LoadSearchIndexSettings()
    {
        if (StartupIndexToggle == null || StartupIndexScopeCombo == null)
            return;

        _updatingSearchIndexSettings = true;
        try
        {
            SearchIndexSettings.MigrateLegacyMacOSDefaultIfNeeded(_settingsService);
            var enabled = SearchIndexSettings.IsEnabled(_settingsService);
            StartupIndexToggle.IsChecked = enabled;
            StartupIndexScopeRow.IsVisible = enabled;
            var scope = SearchIndexSettings.GetScope(_settingsService);
            if (OperatingSystem.IsWindows()
                && StartupIndexScopeCombo.Items.Count > 1
                && StartupIndexScopeCombo.Items[1] is ComboBoxItem defaultItem)
            {
                defaultItem.Content = LocalizationText.Get("settings.search.scope_default.windows");
            }
            StartupIndexScopeCombo.SelectedIndex = scope == StartupIndexScope.Default ? 1 : 0;
            RefreshSearchIndexStatus();
        }
        finally
        {
            _updatingSearchIndexSettings = false;
        }
    }

    private async void OnStartupIndexEnabledChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _updatingSearchIndexSettings || StartupIndexToggle == null) return;
        var enabled = StartupIndexToggle.IsChecked == true;
        SearchIndexSettings.SetEnabled(_settingsService, enabled);
        StartupIndexScopeRow.IsVisible = enabled;
        if (!enabled)
        {
            StopActiveSearchIndexing();
        }
        else
        {
            var version = _indexRequest;
            var ntfsEnabled = await MaybePromptNtfsServiceOnIndexEnableAsync();
            if (!ntfsEnabled && version == _indexRequest && SearchIndexSettings.IsEnabled(_settingsService))
                StartConfiguredSearchIndexing();
        }
        RefreshSearchBackendStatus();
        RefreshSearchIndexStatus();
    }

    private void OnStartupIndexScopeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _updatingSearchIndexSettings || StartupIndexScopeCombo?.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;
        var scope = string.Equals(tag, "default", StringComparison.OrdinalIgnoreCase)
            ? StartupIndexScope.Default
            : StartupIndexScope.Custom;
        SearchIndexSettings.SetScope(_settingsService, scope);
        if (SearchIndexSettings.IsEnabled(_settingsService))
        {
            StopActiveSearchIndexing();
            StartConfiguredSearchIndexing();
        }
        RefreshSearchIndexStatus();
    }

    private async void OnIndexNowClicked(object? sender, RoutedEventArgs e)
    {
        var version = _indexRequest;
        var ntfsEnabled = await MaybePromptNtfsServiceOnIndexEnableAsync();
        if (!ntfsEnabled && version == _indexRequest)
        {
            var activeBackend = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>()?.Current.Kind;
            if (activeBackend == MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn
                && App.Services?.GetService<MacExplorer.Services.Search.INtfsIndexProvider>() is { } ntfs)
            {
                await RefreshNtfsIndexesFromSettingsAsync(ntfs);
                if (!_disposed && version == _indexRequest)
                    StartConfiguredSearchIndexing(incrementalRefresh: true);
            }
            else if (activeBackend != MacExplorer.Services.Search.SearchBackendKind.Everything)
            {
                var mxiStore = GetActiveUnifiedMxiStore();
                if (mxiStore != null)
                    await RefreshMxiIndexesFromSettingsAsync(mxiStore);
                else
                    StartConfiguredSearchIndexing(incrementalRefresh: true);
            }
        }
        RefreshSearchBackendStatus();
        RefreshSearchIndexStatus();
    }

    private MacExplorer.Services.Search.MxiFileIndexStore? GetActiveUnifiedMxiStore()
    {
        var activeBackend = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>()?.Current.Kind;
        var fastActive = activeBackend is MacExplorer.Services.Search.SearchBackendKind.Everything
            or MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn;
        return !fastActive && MacExplorer.Services.Search.MxiIndexPolicy.IsUnifiedMxiEnabled(_settingsService)
            ? App.Services?.GetService<MacExplorer.Services.Search.MxiFileIndexStore>()
            : null;
    }

    private async Task RefreshMxiIndexesFromSettingsAsync(MacExplorer.Services.Search.MxiFileIndexStore mxiStore)
    {
        if (_mxiRefreshing) return;
        var roots = SearchIndexSettings.ResolveStartupRoots(_settingsService, _globalSearchScopeService, verifyDirectories: false);
        var version = _indexRequest;
        var rootsToCrawl = await Task.Run(() => MacExplorer.Services.Search.SearchBackendRoutingHelper.FilterSqliteCrawlRoots(
            roots,
            App.Services?.GetService<MacExplorer.Services.Search.IExternalFilenameIndex>(),
            App.Services?.GetService<MacExplorer.Services.Search.INtfsIndexProvider>()));
        if (version != _indexRequest || rootsToCrawl.Count == 0)
            return;

        _mxiRefreshing = true;
        IndexNowButton.IsEnabled = false;
        StartupIndexStatusText.Text = LocalizationText.Get("settings.search.mxi_refreshing");
        EnsureSearchIndexStatusTimer();
        try
        {
            var includeHidden = !_settingsService.Get("HideDotFolders", true);
            var releaseIfIdle = (App.Services?.GetService<MacExplorer.Services.Search.SearchMemoryCoordinator>()?.ActiveSessionCount ?? 0) == 0;
            var summary = await mxiStore.RefreshRootsAsync(rootsToCrawl, includeHidden, releaseIfIdle);
            if (!_disposed && version == _indexRequest && HostWindow is { } owner)
            {
                var message = summary.UpdatedDirs > 0
                    ? LocalizationText.Get("settings.search.mxi_refreshed", summary.UpdatedDirs)
                    : LocalizationText.Get("settings.search.mxi_up_to_date", summary.ReadyRoots);
                AppToast.ShowSuccess(owner, message);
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
            _mxiRefreshing = false;
            RefreshSearchIndexStatus();
        }
    }

    private void OnStopIndexClicked(object? sender, RoutedEventArgs e)
    {
        StopActiveSearchIndexing();
        RefreshSearchIndexStatus();
    }

    private void SyncCustomSearchIndexRoots()
    {
        if (!SearchIndexSettings.IsEnabled(_settingsService)
            || SearchIndexSettings.GetScope(_settingsService) != StartupIndexScope.Custom)
        {
            RefreshSearchIndexStatus();
            return;
        }

        StopActiveSearchIndexing();
        StartConfiguredSearchIndexing();
        RefreshSearchIndexStatus();
    }

    private async void StartConfiguredSearchIndexing(bool incrementalRefresh = false)
    {
        try
        {
            var roots = SearchIndexSettings.ResolveStartupRoots(_settingsService, _globalSearchScopeService, verifyDirectories: false);
            var version = _indexRequest;
            var rootsToCrawl = await Task.Run(() => MacExplorer.Services.Search.SearchBackendRoutingHelper.FilterSqliteCrawlRoots(
                roots,
                App.Services?.GetService<MacExplorer.Services.Search.IExternalFilenameIndex>(),
                App.Services?.GetService<MacExplorer.Services.Search.INtfsIndexProvider>()));
            if (_disposed || version != _indexRequest || rootsToCrawl.Count == 0)
                return;

            var activeBackend = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>()?.Current.Kind;
            var fastActive = activeBackend is MacExplorer.Services.Search.SearchBackendKind.Everything
                or MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn;
            var mxiStore = !fastActive && MacExplorer.Services.Search.MxiIndexPolicy.IsUnifiedMxiEnabled(_settingsService)
                ? App.Services?.GetService<MacExplorer.Services.Search.MxiFileIndexStore>()
                : null;
            if (mxiStore != null)
            {
                var includeHidden = !_settingsService.Get("HideDotFolders", true);
                EnsureSearchIndexStatusTimer();
                try { await mxiStore.RefreshRootsAsync(rootsToCrawl, includeHidden, true); }
                catch (OperationCanceledException) { }
                catch (Exception ex) { if (!_disposed && HostWindow is { } owner) AppToast.ShowError(owner, ex.Message); }
                return;
            }

            var indexer = App.Services?.GetService<SearchIndexer>();
            if (indexer == null)
                return;

            var includeHiddenFolders = !_settingsService.Get("HideDotFolders", true);
            foreach (var root in rootsToCrawl)
            {
                if (incrementalRefresh)
                    indexer.EnsureIncrementalUpdate(root, includeHiddenFolders);
                else
                    indexer.EnsureRoot(root, includeHiddenFolders);
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private int _indexRequest;
    private int _statusRequest;

    private void StopActiveSearchIndexing()
    {
        _indexRequest++;
        CancelNtfsIndexRefresh();
        App.Services?.GetService<MxiFileIndexStore>()?.StopIndexing();
        if (App.IsSearchIndexerInitialized)
            App.Services?.GetService<SearchIndexer>()?.StopAllRoots();
    }

    private void EnsureSearchIndexStatusTimer()
    {
        if (_disposed) return;
        if (_searchIndexTimer == null)
        {
            _searchIndexTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _searchIndexTimer.Tick += (_, _) =>
            {
                if (_disposed || SettingsTabs.SelectedItem is not LazyTabItem { PageKey: "search" })
                {
                    StopSearchIndexStatusTimer();
                    return;
                }
                RefreshSearchIndexStatus();
            };
        }
        if (!_searchIndexTimer.IsEnabled)
            _searchIndexTimer.Start();
    }

    private void StopSearchIndexStatusTimer()
    {
        if (_searchIndexTimer != null && _searchIndexTimer.IsEnabled)
            _searchIndexTimer.Stop();
    }

    private async void RefreshSearchIndexStatus()
    {
        var version = ++_statusRequest;
        if (StartupIndexStatusText == null || IndexNowButton == null || StopIndexButton == null)
            return;

        var enabled = SearchIndexSettings.IsEnabled(_settingsService);
        var scope = SearchIndexSettings.GetScope(_settingsService);
        var roots = SearchIndexSettings.ResolveStartupRoots(_settingsService, _globalSearchScopeService, verifyDirectories: false);
        var activeBackend = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>()?.Current.Kind;
        if (activeBackend == MacExplorer.Services.Search.SearchBackendKind.Everything)
        {
            StopSearchIndexStatusTimer();
            ToolTip.SetTip(StartupIndexStatusText, null);
            StartupIndexStatusText.Text = LocalizationText.Get("settings.search.everything_managed");
            IndexNowButton.IsEnabled = false;
            StopIndexButton.IsVisible = false;
            return;
        }
        if (activeBackend == MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn
            && App.Services?.GetService<MacExplorer.Services.Search.INtfsIndexProvider>() is { } ntfsProvider)
        {
            if (_ntfsRefreshing)
            {
                StartupIndexStatusText.Text = LocalizationText.Get("search.status.ntfs_building");
                ToolTip.SetTip(StartupIndexStatusText, null);
                IndexNowButton.IsEnabled = false;
                StopIndexButton.IsVisible = true;
                return;
            }
            StopSearchIndexStatusTimer();
            int ntfsTotalDrives;
            int ntfsReadyCount;
            long ntfsTotalBytes;
            try
            {
                (ntfsTotalDrives, ntfsReadyCount, ntfsTotalBytes) = await Task.Run(() =>
                {
                    var volumeRoots = ResolveNtfsIndexVolumeRoots(ntfsProvider);
                    int ready = 0;
                    long total = 0;
                    foreach (var v in volumeRoots)
                    {
                        var bytes = ntfsProvider.GetSnapshotBytes(v);
                        if (bytes > 0) { ready++; total += bytes; }
                    }
                    return (volumeRoots.Count, ready, total);
                });
            }
            catch
            {
                return;
            }
            if (_disposed || version != _statusRequest) return;
            ToolTip.SetTip(StartupIndexStatusText, null);
            StartupIndexStatusText.Text = ntfsReadyCount > 0
                ? LocalizationText.Get("settings.search.ntfs_ready", ntfsReadyCount, FileListStatusFormatter.FormatBytes(ntfsTotalBytes))
                : LocalizationText.Get("settings.search.ntfs_idle");
            IndexNowButton.IsEnabled = ntfsTotalDrives > 0;
            StopIndexButton.IsVisible = false;
            return;
        }

        var fastActive = activeBackend is MacExplorer.Services.Search.SearchBackendKind.Everything
            or MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn;
        var mxiStore = !fastActive && MacExplorer.Services.Search.MxiIndexPolicy.IsUnifiedMxiEnabled(_settingsService)
            ? App.Services?.GetService<MacExplorer.Services.Search.MxiFileIndexStore>()
            : null;
        if (mxiStore != null)
        {
            var (mxiBusy, mxiScanned, mxiPath) = mxiStore.GetBuildProgress();
            if (mxiBusy > 0)
            {
                var displayName = string.IsNullOrEmpty(mxiPath)
                    ? string.Empty
                    : Path.GetFileName(mxiPath) is { Length: > 0 } fileName ? fileName : mxiPath;
                StartupIndexStatusText.Text = displayName.Length > 0
                    ? LocalizationText.Get("search.building.hint_item", mxiScanned.ToString("N0"), displayName)
                    : LocalizationText.Get("search.building.hint", mxiScanned.ToString("N0"));
                ToolTip.SetTip(StartupIndexStatusText, mxiPath);
                IndexNowButton.IsEnabled = false;
                StopIndexButton.IsVisible = true;
                EnsureSearchIndexStatusTimer();
                return;
            }
            if (_mxiRefreshing)
            {
                StartupIndexStatusText.Text = LocalizationText.Get("settings.search.mxi_refreshing");
                ToolTip.SetTip(StartupIndexStatusText, null);
                IndexNowButton.IsEnabled = false;
                StopIndexButton.IsVisible = true;
                EnsureSearchIndexStatusTimer();
                return;
            }
            StopSearchIndexStatusTimer();
            int readyCount;
            long totalBytes;
            try
            {
                (readyCount, totalBytes) = await Task.Run(() =>
                {
                    int ready = 0;
                    long total = 0;
                    foreach (var r in roots)
                    {
                        var bytes = mxiStore.GetSnapshotBytes(r);
                        if (bytes > 0) { ready++; total += bytes; }
                    }
                    return (ready, total);
                });
            }
            catch
            {
                return;
            }
            if (_disposed || version != _statusRequest) return;
            ToolTip.SetTip(StartupIndexStatusText, null);
            StartupIndexStatusText.Text = readyCount > 0
                ? LocalizationText.Get("settings.search.mxi_ready", readyCount, FileListStatusFormatter.FormatBytes(totalBytes))
                : LocalizationText.Get("settings.search.mxi_idle");
            IndexNowButton.IsEnabled = roots.Count > 0;
            StopIndexButton.IsVisible = false;
            return;
        }

        var (totalRoots, busyRoots, processedEntries, changedEntries, currentPath, isIncremental) =
            App.IsSearchIndexerInitialized && App.Services?.GetService<SearchIndexer>() is { } indexer
                ? indexer.GetRuntimeProgress()
                : (0, 0, 0L, 0L, null, false);

        if (busyRoots > 0)
        {
            var displayName = string.IsNullOrEmpty(currentPath)
                ? string.Empty
                : Path.GetFileName(currentPath) is { Length: > 0 } fileName ? fileName : currentPath;
            StartupIndexStatusText.Text = isIncremental
                ? (displayName.Length > 0
                    ? string.Format(LocalizationText.Get("settings.search.status_incremental_item"), processedEntries, changedEntries, displayName)
                    : string.Format(LocalizationText.Get("settings.search.status_incremental"), processedEntries, changedEntries))
                : (displayName.Length > 0
                    ? string.Format(LocalizationText.Get("settings.search.status_running_item"), processedEntries, displayName)
                    : string.Format(LocalizationText.Get("settings.search.status_running"), busyRoots));
            ToolTip.SetTip(StartupIndexStatusText, currentPath);
            EnsureSearchIndexStatusTimer();
        }
        else
        {
            StopSearchIndexStatusTimer();
            ToolTip.SetTip(StartupIndexStatusText, null);
            if (totalRoots > 0)
                StartupIndexStatusText.Text = string.Format(LocalizationText.Get("settings.search.status_idle"), totalRoots);
            else if (!enabled)
                StartupIndexStatusText.Text = LocalizationText.Get("settings.search.status_off");
            else if (scope == StartupIndexScope.Custom && roots.Count == 0)
                StartupIndexStatusText.Text = LocalizationText.Get("settings.search.status_empty_custom");
            else
                StartupIndexStatusText.Text = string.Format(LocalizationText.Get("settings.search.status_idle"), roots.Count);
        }

        IndexNowButton.IsEnabled = roots.Count > 0 && busyRoots == 0;
        StopIndexButton.IsVisible = totalRoots > 0 || busyRoots > 0;
    }

    private static string NormalizeSearchLocation(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch (ArgumentException) { return path.Trim(); }
    }

    private static string FormatSearchLocation(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (path.Equals(home, StringComparison.OrdinalIgnoreCase)) return "~";
        if (path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "~" + path[home.Length..];
        return path;
    }

    private void OnSettingsActivated(object? sender, EventArgs e)
    {
        if (_pagesReady && IsPageLoaded("general"))
        {
            GeneralStatusBorder.IsVisible = false;
            RefreshDefaultManager();
        }
    }

    private void RefreshDefaultManager()
    {
        if (!DistributionChannel.SupportsSystemIntegration) return;
        var status = _defaultAppService.GetFolderHandlerStatus();
        var initializing = _initializing;
        _initializing = true;
        try
        {
            DefaultManagerDescription.Text = _localizationService.Get(
                OperatingSystem.IsWindows() ? "settings.default_manager.description.windows" : "settings.default_manager.description");
            DefaultManagerToggle.IsEnabled = status.IsDefault.HasValue;
            if (status.IsDefault.HasValue) DefaultManagerToggle.IsChecked = status.IsDefault.Value;
            var key = status.IsDefault == null || status.RequiresRestart == null
                ? "settings.default_manager.read_failed"
                : status.IsPartial ? "settings.default_manager.partial"
                : status.RequiresRestart == true
                    ? status.IsDefault == true ? "settings.default_manager.pending" : "settings.default_manager.restore_pending"
                    : null;
            DefaultManagerStatus.Text = key == null ? null : _localizationService.Get(key);
            DefaultManagerStatus.IsVisible = key != null;
        }
        finally { _initializing = initializing; }
    }

    private void OnDefaultManagerChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        var enabled = DefaultManagerToggle.IsChecked == true;
        var result = enabled
            ? _defaultAppService.SetAsDefaultFolderHandler()
            : _defaultAppService.ResetDefaultFolderHandler();

        GeneralStatusBorder.IsVisible = true;
        GeneralStatusBorder.Background = new SolidColorBrush(Color.Parse(result.Success ? "#1834C759" : "#18FF3B30"));
        GeneralStatusText.Foreground = new SolidColorBrush(Color.Parse(result.Success ? "#2D8A4E" : "#D63030"));
        GeneralStatusText.Text = result.Message;

        RefreshDefaultManager();
    }

    private void OnAiAnalysisChanged(object? sender, RoutedEventArgs e)
    {
        if (!_initializing && ViewModel != null && AiViewModel.IsSupportedOnCurrentPlatform)
            ViewModel.IsAiAnalysisEnabled = AiAnalysisToggle.IsChecked == true;
    }

    private void RefreshWindowsOptionalComponents()
    {
        if (!OperatingSystem.IsWindows())
        {
            WindowsOptionalComponentsGroup.IsVisible = false;
            return;
        }

        WindowsOptionalComponentsGroup.IsVisible = true;
        UpdateOptionalComponentRow(
            OptionalComponentId.Ffmpeg,
            FfmpegComponentStatus,
            FfmpegDownloadButton,
            FfmpegRemoveButton,
            "按需下载，用于完整音视频转码与高级格式支持");
        var showOnnxComponent = AiViewModel.IsSupportedOnCurrentPlatform;
        OnnxComponentRow.IsVisible = showOnnxComponent;
        FfmpegComponentRow.Classes.Set("settings-divider", showOnnxComponent);
        if (showOnnxComponent)
        {
            UpdateOptionalComponentRow(
                OptionalComponentId.OnnxAiModels,
                OnnxComponentStatus,
                OnnxDownloadButton,
                OnnxRemoveButton,
                "系统已内置文字识别（OCR），按需下载此包启用人脸聚类与场景分类");
        }
    }

    private void UpdateOptionalComponentRow(
        OptionalComponentId id,
        TextBlock statusText,
        Button downloadBtn,
        Button removeBtn,
        string defaultDescription)
    {
        var status = _optionalComponents.GetStatus(id);
        if (status.IsInstalled)
        {
            statusText.Text = status.IsSystemProvided
                ? $"已检测到系统内置版本（{Path.GetFileName(status.ResolvedPrimaryPath)}）"
                : $"已安装（{FormatComponentBytes(status.InstalledBytes)}）";
            downloadBtn.Content = "重新下载";
            removeBtn.IsVisible = !status.IsSystemProvided;
        }
        else
        {
            statusText.Text = defaultDescription;
            downloadBtn.Content = "下载";
            removeBtn.IsVisible = false;
        }
        downloadBtn.IsEnabled = true;
    }

    private async void OnDownloadFfmpegComponent(object? sender, RoutedEventArgs e)
        => await DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg, FfmpegComponentStatus, FfmpegDownloadButton, FfmpegRemoveButton);

    private void OnRemoveFfmpegComponent(object? sender, RoutedEventArgs e)
    {
        _optionalComponents.Remove(OptionalComponentId.Ffmpeg);
        RefreshWindowsOptionalComponents();
    }

    private async void OnDownloadOnnxComponent(object? sender, RoutedEventArgs e)
        => await DownloadOptionalComponentAsync(OptionalComponentId.OnnxAiModels, OnnxComponentStatus, OnnxDownloadButton, OnnxRemoveButton);

    private void OnRemoveOnnxComponent(object? sender, RoutedEventArgs e)
    {
        _optionalComponents.Remove(OptionalComponentId.OnnxAiModels);
        RefreshWindowsOptionalComponents();
    }

    private async Task DownloadOptionalComponentAsync(
        OptionalComponentId id,
        TextBlock statusText,
        Button downloadBtn,
        Button removeBtn)
    {
        downloadBtn.IsEnabled = false;
        removeBtn.IsVisible = false;
        statusText.Text = "正在连接下载...";
        try
        {
            var progress = new Progress<double>(pct => statusText.Text = $"正在下载... {pct:0}%");
            await _optionalComponents.InstallFromUrlAsync(id, progress: progress);
            RefreshWindowsOptionalComponents();
        }
        catch (Exception ex)
        {
            statusText.Text = $"下载失败：{ex.Message}";
            downloadBtn.IsEnabled = true;
        }
    }

    private static string FormatComponentBytes(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{Math.Max(1, bytes / 1024)} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }

    private void OnFileDisplayChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || ViewModel == null || sender is not ToggleSwitch { Tag: string tag } toggle) return;
        var value = toggle.IsChecked == true;
        switch (tag)
        {
            case "system": ViewModel.HideSystemFiles = value; break;
            case "files": ViewModel.HideDotFiles = value; break;
            case "folders": ViewModel.HideDotFolders = value; break;
        }
    }

    private void OnSidebarSettingChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || sender is not ToggleSwitch { Tag: string key } toggle) return;
        _settingsService.Set(key, toggle.IsChecked == true);
        ViewModel?.LoadSidebarVisibility();
        ViewModel?.NotifySidebarVisibilityChanged();
    }

    private void OnThemeModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || ThemeModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode }) return;
        _themeService.SetThemeMode(mode);
        _interactionStyleService.ApplyCurrentTheme();
    }

    private void OnTypographyPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || TypographyPresetCombo.SelectedItem is not ComboBoxItem { Tag: string preset }) return;
        _typographyService.SetPreset(preset switch
        {
            "small" => FontSizePreset.Small,
            "large" => FontSizePreset.Large,
            _ => FontSizePreset.Standard
        });
    }

    private void LoadInteractionStyleSettings()
    {
        InteractionPalette.ColorChanged -= OnInteractionPaletteColorChanged;
        InteractionPalette.ColorChanged += OnInteractionPaletteColorChanged;
        InteractionPalette.ResetRequested -= OnResetInteractionColors;
        InteractionPalette.ResetRequested += OnResetInteractionColors;
        _editingInteractionTheme = _interactionStyleService.CurrentTheme;
        _updatingInteractionStyleSettings = true;
        InteractionThemeVariantCombo.SelectedIndex = _editingInteractionTheme == InteractionThemeVariant.Dark ? 1 : 0;
        _updatingInteractionStyleSettings = false;
        RefreshInteractionColorEditor();
        InteractionStyleStatusText.IsVisible = false;
    }

    private void OnInteractionThemeVariantChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_initializing || _updatingInteractionStyleSettings
            || InteractionThemeVariantCombo.SelectedItem is not ComboBoxItem { Tag: string theme })
            return;

        _editingInteractionTheme = theme == "dark" ? InteractionThemeVariant.Dark : InteractionThemeVariant.Light;
        RefreshInteractionColorEditor();
    }

    private void OnInteractionTokenSelected(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !TryGetInteractionToken(tag, out var token)) return;
        _selectedInteractionToken = token;
        RefreshInteractionColorEditor();
    }

    private void OnInteractionPaletteColorChanged(string color)
    {
        if (!_interactionStyleService.TrySetColor(_selectedInteractionToken, _editingInteractionTheme, color)) return;
        InteractionStyleStatusText.IsVisible = false;
        RefreshInteractionColorRows();
    }

    private void OnResetInteractionColors()
    {
        _interactionStyleService.ResetColors(_editingInteractionTheme);
        InteractionStyleStatusText.IsVisible = false;
        RefreshInteractionColorEditor();
    }

    private void RefreshInteractionColorEditor()
    {
        _updatingInteractionStyleSettings = true;
        try
        {
            RefreshInteractionColorRows();
            InteractionSelectedTokenText.Text = LocalizationText.Get("正在设置：{0}（{1}）", GetInteractionTokenName(_selectedInteractionToken), GetInteractionThemeName(_editingInteractionTheme));
            InteractionPalette.Configure(InteractionStyleService.PaletteColors,
                _interactionStyleService.GetColor(_selectedInteractionToken, _editingInteractionTheme), InteractionSelectedTokenText.Text);
        }
        finally { _updatingInteractionStyleSettings = false; }
    }

    private void RefreshInteractionColorRows()
    {
        UpdateInteractionColorRow(InteractionStyleToken.Hover, InteractionHoverColorPreview, InteractionHoverColorValue, InteractionHoverColorButton);
        UpdateInteractionColorRow(InteractionStyleToken.Selected, InteractionSelectedColorPreview, InteractionSelectedColorValue, InteractionSelectedColorButton);
        UpdateInteractionColorRow(InteractionStyleToken.SelectedHover, InteractionSelectedHoverColorPreview, InteractionSelectedHoverColorValue, InteractionSelectedHoverColorButton);
        UpdateInteractionColorRow(InteractionStyleToken.TextHighlight, InteractionTextHighlightColorPreview, InteractionTextHighlightColorValue, InteractionTextHighlightColorButton);
    }

    private void UpdateInteractionColorRow(InteractionStyleToken token, Border preview, TextBlock value, Button button)
    {
        var color = _interactionStyleService.GetColor(token, _editingInteractionTheme);
        preview.Background = new SolidColorBrush(Color.Parse(color));
        value.Text = color;
        button.Classes.Set("selected", token == _selectedInteractionToken);
    }

    private static string GetInteractionTokenName(InteractionStyleToken token) => token switch
    {
        InteractionStyleToken.Hover => LocalizationText.Get("悬停"),
        InteractionStyleToken.Selected => LocalizationText.Get("选中或已勾选"),
        InteractionStyleToken.SelectedHover => LocalizationText.Get("选中时悬停"),
        InteractionStyleToken.TextHighlight => LocalizationText.Get("文本高亮"),
        _ => throw new ArgumentOutOfRangeException(nameof(token), token, null)
    };

    private static string GetInteractionThemeName(InteractionThemeVariant theme) => theme == InteractionThemeVariant.Dark
        ? LocalizationText.Get("深色主题")
        : LocalizationText.Get("浅色主题");

    private static bool TryGetInteractionToken(string value, out InteractionStyleToken token)
    {
        token = value switch
        {
            "hover" => InteractionStyleToken.Hover,
            "selected" => InteractionStyleToken.Selected,
            "selected-hover" => InteractionStyleToken.SelectedHover,
            "text-highlight" => InteractionStyleToken.TextHighlight,
            _ => default
        };
        return value is "hover" or "selected" or "selected-hover" or "text-highlight";
    }

    private async void ToggleAddApplicationPopup(object? sender, RoutedEventArgs e)
    {
        AddApplicationPopup.IsOpen = !AddApplicationPopup.IsOpen;
        if (!AddApplicationPopup.IsOpen || _installedAppsLoaded) return;

        InstalledAppsLoadingText.IsVisible = true;
        _installedApps = await _openWithService.GetInstalledAppsAsync();
        _installedAppsLoaded = true;
        InstalledAppsLoadingText.IsVisible = false;
        RebuildInstalledApps();
    }

    private void OnApplicationSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (_installedAppsLoaded) RebuildInstalledApps();
    }

    private void RebuildInstalledApps()
    {
        var renderVersion = ++_installedAppsRenderVersion;
        InstalledAppsPanel.Children.Clear();
        var existing = _openWithApps.Select(app => app.BundleId).ToHashSet(StringComparer.Ordinal);
        var query = _installedApps.Where(app => !existing.Contains(app.BundleId));
        if (!string.IsNullOrWhiteSpace(ApplicationSearchBox.Text))
            query = query.Where(app => app.Name.Contains(ApplicationSearchBox.Text, StringComparison.OrdinalIgnoreCase));

        var apps = query.Take(5).ToList();
        foreach (var app in apps)
        {
            var row = new AppButton
            {
                Tag = app,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                Classes = { "ghost", "toolbar-popup-item" },
                Content = CreateAppIdentity(app.Name, app.IconBase64, 18)
            };

            AutomationProperties.SetName(row, LocalizationText.Get("添加 {0}", app.Name));
            row.Click += AddApplication;
            InstalledAppsPanel.Children.Add(row);
            _ = LoadInstalledAppIconAsync(app, row, renderVersion);
        }

        if (apps.Count == 0)
            InstalledAppsPanel.Children.Add(AppTypography.BindFontSize(new TextBlock
            {
                Text = _installedApps.Count == 0 ? LocalizationText.Get("未找到已安装的应用") : LocalizationText.Get("没有匹配的应用"),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Margin = new Thickness(0, 12),
                Classes = { "settings-description" }
            }, AppTypography.Label));
    }

    private async Task LoadInstalledAppIconAsync(AppListItem app, Button row, int renderVersion)
    {
        if (!string.IsNullOrWhiteSpace(app.IconBase64) || string.IsNullOrWhiteSpace(app.AppPath)) return;
        try
        {
            var icon = await _openWithService.GetAppIconBase64ByPathAsync(app.AppPath);
            if (string.IsNullOrWhiteSpace(icon)) return;

            app.IconBase64 = icon;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (renderVersion != _installedAppsRenderVersion) return;
                if (!InstalledAppsPanel.Children.Contains(row)) return;
                if (!ReferenceEquals(row.Tag, app)) return;
                row.Content = CreateAppIdentity(app.Name, app.IconBase64, 18);
            });
        }
        catch { }
    }

    private async void AddApplication(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: AppListItem app }) return;
        await _openWithService.AddAsync(app.BundleId, app.Name, isTopLevel: true, app.IconBase64);
        AddApplicationPopup.IsOpen = false;
        ApplicationSearchBox.Text = string.Empty;
        await LoadOpenWithAppsAsync();
        RebuildInstalledApps();
    }

    private async Task LoadOpenWithAppsAsync()
    {
        var apps = await _openWithService.GetAllAsync();
        if (_updateCancellation.IsCancellationRequested) return;
        _openWithApps = apps;
        RebuildConfiguredApps();
    }

    private void RebuildConfiguredApps()
    {
        ConfiguredAppsPanel.Children.Clear();
        EmptyApplicationsPanel.IsVisible = _openWithApps.Count == 0;
        if (_openWithApps.Count == 0) return;

        for (var i = 0; i < _openWithApps.Count; i++)
        {
            var app = _openWithApps[i];
            var toggle = new ToggleSwitch
            {
                Tag = app,
                Classes = { "settings-toggle", "compact" },
                IsChecked = app.IsTopLevel,
                OnContent = string.Empty,
                OffContent = string.Empty,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            AutomationProperties.SetName(toggle, LocalizationText.Get("在右键菜单首层显示 {0}", app.DisplayLabel));
            toggle.IsCheckedChanged += OnTopLevelChanged;

            var delete = new AppButton
            {
                Tag = app,
                Classes = { "ghost", "openwith-delete" },
                Content = new PathIcon { Data = Geometry.Parse(Assets.Icons.Delete), Width = 14, Height = 14 }
            };
            ToolTip.SetTip(delete, LocalizationText.Get("删除"));
            AutomationProperties.SetName(delete, LocalizationText.Get("移除 {0}", app.DisplayLabel));
            delete.Click += RemoveApplication;

            var actions = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Spacing = 10,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            if (!BuiltInOpenWithActions.IsBuiltIn(app.BundleId))
                actions.Children.Add(delete);
            actions.Children.Add(toggle);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*,Auto"), ColumnSpacing = 12 };
            var icon = CreateAppIcon(app.IconBase64, 28);
            var textGroup = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
            var title = new TextBlock
            {
                Text = app.DisplayLabel,
                Classes = { "settings-label" },
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            ToolTip.SetTip(title, app.DisplayLabel);
            textGroup.Children.Add(title);
            textGroup.Children.Add(new TextBlock
            {
                Text = app.IsTopLevel ? LocalizationText.Get("显示在右键菜单首层") : LocalizationText.Get("收进「打开方式」子菜单"),
                Classes = { "settings-description" }
            });
            grid.Children.Add(icon);
            Grid.SetColumn(textGroup, 1);
            grid.Children.Add(textGroup);
            Grid.SetColumn(actions, 2);
            grid.Children.Add(actions);
            var row = new Border { Classes = { "settings-row" }, Child = grid };
            if (i < _openWithApps.Count - 1) row.Classes.Add("settings-divider");
            ConfiguredAppsPanel.Children.Add(row);
        }
    }

    private static Control CreateAppIcon(string? iconBase64, double iconSize)
    {
        var bitmap = DecodeBitmap(iconBase64);
        if (bitmap != null)
        {
            return new Image
            {
                Source = bitmap,
                Width = iconSize,
                Height = iconSize,
                Stretch = Stretch.Uniform,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            };
        }
        return new PathIcon
        {
            Data = Geometry.Parse(Assets.Icons.CodeEditor),
            Width = iconSize,
            Height = iconSize,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
    }

    private async void OnTopLevelChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is not ToggleSwitch { Tag: OpenWithApp app } toggle) return;
        toggle.IsCheckedChanged -= OnTopLevelChanged;
        await _openWithService.UpdateAsync(app.Id, null, toggle.IsChecked == true, null);
        await LoadOpenWithAppsAsync();
    }

    private async void RemoveApplication(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: OpenWithApp app }) return;
        await _openWithService.RemoveAsync(app.Id);
        await LoadOpenWithAppsAsync();
        if (_installedAppsLoaded) RebuildInstalledApps();
    }

    private static Grid CreateAppIdentity(string label, string? iconBase64, double iconSize)
    {
        var panel = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{iconSize},*"),
            ColumnSpacing = 8,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var bitmap = DecodeBitmap(iconBase64);
        if (bitmap != null)
            panel.Children.Add(new Image { Source = bitmap, Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform });
        else
            panel.Children.Add(new PathIcon { Data = Geometry.Parse(Assets.Icons.CodeEditor), Width = iconSize, Height = iconSize });
        var text = AppTypography.BindFontSize(new TextBlock
        {
            Text = label,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        }, AppTypography.Body);
        ToolTip.SetTip(text, label);
        Grid.SetColumn(text, 1);
        panel.Children.Add(text);
        return panel;
    }

    private static Bitmap? DecodeBitmap(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            var comma = base64.IndexOf(',');
            var payload = base64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0 ? base64[(comma + 1)..] : base64;
            using var stream = new MemoryStream(Convert.FromBase64String(payload));
            return new Bitmap(stream);
        }
        catch { return null; }
    }

    private async void OnUpdateButtonClick(object? sender, RoutedEventArgs e)
    {
        if (_updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing or UpdateState.OpeningStore)
            return;

        if (_availableVersion != null
            && _updateState is UpdateState.UpdateAvailable or UpdateState.Error)
        {
            if (_appUpdateService.UpdatePageUri is { } storePage)
            {
                SetUpdateState(UpdateState.OpeningStore, _localizationService["updates.store_opening"]);
                try
                {
                    var opened = HostLauncher != null && await HostLauncher.LaunchUriAsync(storePage);
                    if (_updateCancellation.IsCancellationRequested) return;
                    SetUpdateState(opened ? UpdateState.UpdateAvailable : UpdateState.Error,
                        _localizationService[opened ? "updates.store_opened" : "updates.store_open_failed"]);
                }
                catch (Exception)
                {
                    if (!_updateCancellation.IsCancellationRequested)
                        SetUpdateState(UpdateState.Error, _localizationService["updates.store_open_failed"]);
                }
                return;
            }

            SetUpdateState(UpdateState.Downloading, "准备下载...");
            using var progressLifetime = CancellationTokenSource.CreateLinkedTokenSource(_updateCancellation.Token);
            var progressToken = progressLifetime.Token;
            try
            {
                var progress = new Progress<(double Progress, string Status)>(report =>
                {
                    if (!progressToken.IsCancellationRequested) ApplyUpdateProgress(report);
                });
                await _appUpdateService.DownloadAndInstallAsync(_availableVersion, progress, _updateCancellation.Token);
            }
            catch (OperationCanceledException) when (_updateCancellation.IsCancellationRequested) { return; }
            catch (Exception ex) { SetUpdateState(UpdateState.Error, LocalizationText.Get("更新失败: {0}", ex.Message)); }
            finally { progressLifetime.Cancel(); }
            return;
        }

        _availableVersion = null;
        ChangelogBorder.IsVisible = false;
        SetUpdateState(UpdateState.Checking, _appUpdateService.UpdatePageUri != null
            ? _localizationService["updates.store_checking"]
            : LocalizationText.Get("正在连接更新服务器..."));
        try
        {
            var details = await _appUpdateService.GetVersionDetailsAsync(_updateCancellation.Token);
            if (_updateCancellation.IsCancellationRequested) return;
            var hasUpdate = details != null
                && AppUpdateService.TryParseVersion(details.Version, out var latest)
                && AppUpdateService.TryParseVersion(_appUpdateService.CurrentVersion, out var current)
                && latest > current;
            if (!hasUpdate)
            {
                _updateMonitor?.ClearAvailableUpdate();
                SetUpdateState(UpdateState.NoUpdate, LocalizationText.Get("当前已是最新版本"));
                if (details != null) DisplayChangelog(details);
            }
            else
            {
                _updateMonitor?.ReportAvailableUpdate(details!, notify: false);
                DisplayAvailableUpdate(details!);
            }
        }
        catch (OperationCanceledException) when (_updateCancellation.IsCancellationRequested) { return; }
        catch (Exception ex) { SetUpdateState(UpdateState.Error, LocalizationText.Get("检查失败: {0}", ex.Message)); }
    }

    private void RefreshAboutVersion()
    {
        AboutTagline.Text = _localizationService[OperatingSystem.IsWindows() ? "about.tagline.windows" : "ui.138"];
        var channel = DistributionChannel.IsAppStore
            ? _localizationService["about.channel.store"]
            : _localizationService["about.channel.website"];
        AboutVersion.Text = $"{_localizationService.Get("settings.version", _appUpdateService.CurrentVersion)} · {channel}";
    }

    private void RefreshReviewButton()
    {
        var key = DistributionChannel.IsAppStore ? "settings.review.store" : "settings.review.github";
        ReviewButton.Content = _localizationService[key];
        var hint = _localizationService[key + ".tip"];
        ToolTip.SetTip(ReviewButton, hint);
        AutomationProperties.SetName(ReviewButton, hint);
    }

    private async void OnReview(object? sender, RoutedEventArgs e)
    {
        var uri = DistributionChannel.IsAppStore
            ? AppStoreUpdateService.ReviewPageUri
            : new Uri(IssueReportService.GitHubRepoUrl);
        try
        {
            if (HostLauncher == null || !await HostLauncher.LaunchUriAsync(uri))
                ShowErrorToast(_localizationService["settings.review.open_failed"]);
        }
        catch (Exception)
        {
            ShowErrorToast(_localizationService["settings.review.open_failed"]);
        }
    }

    internal void ShowAbout()
    {
        SelectPage("about");
    }

    internal void ShowAvailableUpdate(VersionInfo version)
    {
        SelectPage("about");
        if (_updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing)
            return;
        DisplayAvailableUpdate(version);
    }

    private void DisplayAvailableUpdate(VersionInfo version)
    {
        _availableVersion = version;
        SetUpdateState(UpdateState.UpdateAvailable, LocalizationText.Get("发现新版本 {0}", version.Version));
        DisplayChangelog(version);
    }

    private void DisplayChangelog(VersionInfo version)
    {
        if (version.History is { } history)
        {
            ChangelogTitle.Text = LocalizationText.Get("更新日志 · 当前版本 {0} · 最新版本 {1}", _appUpdateService.CurrentVersion, version.Version);
            ChangelogText.Text = string.Join("\n\n────────────\n\n", history.Select(release =>
            {
                var date = DateTime.TryParse(release.DateTime, out var parsed) ? parsed.ToString("yyyy-MM-dd") : release.DateTime;
                var label = release.Version == _appUpdateService.CurrentVersion ? LocalizationText.Get("（当前版本）") : "";
                var title = LocalizationText.Get("版本 {0}{1}", release.Version, label) + (string.IsNullOrWhiteSpace(date) ? "" : $" · {date}");
                return title + "\n\n" + (string.IsNullOrWhiteSpace(release.Memo) ? LocalizationText.Get("此版本暂无更新日志。") : release.Memo);
            }));
            if (history.Count == 0) ChangelogText.Text = LocalizationText.Get("服务器暂无当前版本的更新日志。");
            ChangelogBorder.IsVisible = true;
            return;
        }
        var releaseDate = DateTime.TryParse(version.DateTime, out var parsedDate)
            ? parsedDate.ToString("yyyy-MM-dd")
            : version.DateTime;
        ChangelogTitle.Text = string.IsNullOrWhiteSpace(releaseDate)
            ? LocalizationText.Get("版本 {0} 更新内容", version.Version)
            : LocalizationText.Get("版本 {0} · {1}", version.Version, releaseDate);
        ChangelogText.Text = version.Memo;
        ChangelogBorder.IsVisible = !string.IsNullOrWhiteSpace(version.Memo);
    }

    private void ApplyUpdateProgress((double Progress, string Status) report)
    {
        if (_updateState is not UpdateState.Downloading and not UpdateState.Installing) return;

        var installing = report.Status.Contains("解压", StringComparison.Ordinal)
                         || report.Status.Contains("校验", StringComparison.Ordinal)
                         || report.Status.Contains("安装", StringComparison.Ordinal)
                         || report.Status.Contains("重启", StringComparison.Ordinal);
        if (_updateState == UpdateState.Installing && !installing) return;

        var nextState = installing ? UpdateState.Installing : UpdateState.Downloading;
        if (_updateState != nextState) SetUpdateState(nextState, report.Status);
        else UpdateStatus.Text = report.Status;

        UpdateProgress.IsIndeterminate = report.Progress < 0 || installing;
        if (report.Progress >= 0) UpdateProgress.Value = Math.Clamp(report.Progress, 0, 100);
    }

    private void SetUpdateState(UpdateState state, string status)
    {
        _updateState = state;
        UpdateStatus.Text = status;
        UpdateProgress.IsIndeterminate = false;
        RefreshUpdateButtonText();

        switch (state)
        {
            case UpdateState.Checking:
            case UpdateState.OpeningStore:
                UpdateButton.IsVisible = true;
                UpdateButton.IsEnabled = false;
                UpdateProgress.IsVisible = false;
                break;
            case UpdateState.UpdateAvailable:
                UpdateButton.IsVisible = true;
                UpdateButton.IsEnabled = true;
                UpdateProgress.IsVisible = false;
                break;
            case UpdateState.Downloading:
                UpdateButton.IsVisible = false;
                UpdateButton.IsEnabled = false;
                UpdateProgress.IsVisible = true;
                UpdateProgress.Value = 0;
                break;
            case UpdateState.Installing:
                UpdateButton.IsVisible = false;
                UpdateButton.IsEnabled = false;
                UpdateProgress.IsVisible = true;
                UpdateProgress.IsIndeterminate = true;
                break;
            case UpdateState.Error:
                UpdateButton.IsVisible = true;
                UpdateButton.IsEnabled = true;
                UpdateProgress.IsVisible = false;
                break;
            case UpdateState.Idle:
            case UpdateState.NoUpdate:
            default:
                UpdateButton.IsVisible = true;
                UpdateButton.IsEnabled = true;
                UpdateProgress.IsVisible = false;
                break;
        }
    }

    private void RefreshUpdateButtonText()
    {
        UpdateButton.Content = _updateState switch
        {
            UpdateState.Checking => _localizationService["ui.695"],
            UpdateState.OpeningStore => _localizationService["updates.store_opening"],
            UpdateState.UpdateAvailable => _appUpdateService.UpdatePageUri != null
                ? _localizationService["updates.open_store"] : _localizationService["ui.696"],
            UpdateState.Error => _availableVersion == null ? _localizationService["ui.595"]
                : _appUpdateService.UpdatePageUri != null ? _localizationService["updates.open_store"]
                : _localizationService["ui.697"],
            _ => _localizationService["ui.220"]
        };
    }

    private enum UpdateState
    {
        Idle,
        Checking,
        OpeningStore,
        NoUpdate,
        UpdateAvailable,
        Downloading,
        Installing,
        Error,
    }
}
