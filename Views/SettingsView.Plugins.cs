using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private const string PluginMarketClientIdKey = "plugin_market_client_id";
    private const int MaxCustomPluginIconBytes = 50 * 1024;
    private const long MaxPluginIconPixels = 4_000_000;
    private static readonly HttpClient SharedPluginMarketHttp = PluginMarketClient.CreateHttpClient();
    private static readonly WeakBitmapCache PluginIconBitmapCache = new(16L * 1024 * 1024, maxEntries: 256);
    private static readonly ConcurrentDictionary<string, Lazy<Task<Bitmap?>>> RemotePluginIconLoads = new(StringComparer.Ordinal);

    private enum PluginSubTab { Discover, Installed, BuiltIn }

    private PluginManager? _plugins;
    private PluginMarketClient? _pluginMarket;
    private bool _pluginsClosed;
    private PluginSubTab _pluginTab = DistributionChannel.IsAppStore ? PluginSubTab.Installed : PluginSubTab.Discover;
    private string _marketKeyword = "";
    private string _marketCategory = "all";
    private string _marketSource = "all";
    private string _marketSort = "hot";
    private int _marketPage = 0;
    private bool _marketHasMore;
    private int _marketTotal;
    private bool _marketLoading;
    private bool _discoverLoading;
    private string? _marketError;
    private PluginMarketDiscoverResponse? _marketDiscover;
    private readonly List<PluginMarketItem> _marketItems = [];
    private PluginMarketCategoryCount[] _marketCategories = [];
    private CancellationTokenSource? _marketCts;
    private CancellationTokenSource? _discoverCts;
    private bool _pluginMarketChromeActive;
    private bool _updatingGroupPluginMenusToggle;
    private string _pluginMarketUiCulture = "";
    private int _pluginMarketExternalCount;
    private int _pluginMarketBuiltInCount;
    private StackPanel? _marketHeroHost;
    private StackPanel? _marketFilterHost;
    private StackPanel? _marketListHost;
    private StackPanel? _marketFooterHost;
    private string? _marketHeroRenderKey;
    private string? _marketFilterRenderKey;
    private string? _marketListRenderKey;
    private AppButton? _marketSearchButton;
    private AppButton? _marketRefreshButton;
    private AppButton? _marketMoreButton;
    private bool _pluginCollectionChromeActive;
    private PluginSubTab _pluginCollectionTab = PluginSubTab.Installed;
    private string _pluginCollectionUiCulture = "";
    private int _pluginCollectionExternalCount;
    private int _pluginCollectionBuiltInCount;
    private Control? _pluginCollectionToolbar;
    private StackPanel? _pluginCollectionHost;
    private StackPanel? _pluginCollectionCardsHost;
    private StackPanel? _pluginCollectionEmptyHost;
    private StackPanel? _pluginCollectionFooterHost;
    private readonly Dictionary<string, PluginCardState> _pluginCardStates = new(StringComparer.Ordinal);

    private sealed class PluginCardState(
        Border card,
        Grid header,
        ToggleSwitch toggle,
        StackPanel details,
        StackPanel actions)
    {
        public Border Card { get; } = card;
        public Grid Header { get; } = header;
        public ToggleSwitch Toggle { get; } = toggle;
        public StackPanel Details { get; } = details;
        public StackPanel Actions { get; } = actions;
        public Control? Icon { get; set; }
        public string IconKey { get; set; } = "";
        public string ContentKey { get; set; } = "";
        public bool Updating { get; set; }
    }

    private string GetOrCreateMarketClientId()
    {
        var existing = _settingsService.Get(PluginMarketClientIdKey, "");
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        var created = Guid.NewGuid().ToString("N");
        _settingsService.Set(PluginMarketClientIdKey, created);
        return created;
    }

    private async Task InitializePluginsAsync()
    {
        SyncGroupPluginMenusToggle();
        _plugins = App.Services?.GetService<PluginManager>();
        if (_plugins == null) return;
        if (!DistributionChannel.IsAppStore && _pluginMarket == null)
            _pluginMarket = new PluginMarketClient(SharedPluginMarketHttp);
        _plugins.Changed -= OnPluginRegistryChanged;
        _plugins.Changed += OnPluginRegistryChanged;
        await RunPluginActionAsync(() => _plugins.InitializeAsync());
        if (!DistributionChannel.IsAppStore && _pluginTab == PluginSubTab.Discover && _marketDiscover == null && _marketItems.Count == 0 && !_marketLoading)
            _ = LoadPluginDiscoverAndListAsync();
    }

    private void DisposePlugins()
    {
        _pluginsClosed = true;
        PluginIconBitmapCache.TrimMemory(DateTime.UtcNow.AddSeconds(1));
        CancelMarketRequest(ref _marketCts);
        CancelMarketRequest(ref _discoverCts);
        ResetPluginMarketShell();
        ResetPluginCollectionShell();
        if (_plugins != null)
            _plugins.Changed -= OnPluginRegistryChanged;
    }

    private void OnPluginMenuSettingChanged(string key)
    {
        if (key != PluginMenuPreferences.GroupInExtensionsKey || _disposed || _pluginsClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _pluginsClosed || !IsPageLoaded("plugins")) return;
            SyncGroupPluginMenusToggle();
            if (_plugins != null) RenderPlugins();
        });
    }

    private void SyncGroupPluginMenusToggle()
    {
        if (!IsPageLoaded("plugins") || GroupPluginMenusToggle == null) return;
        var grouped = PluginMenuPreferences.ShouldGroupInExtensions(_settingsService);
        if (GroupPluginMenusToggle.IsChecked == grouped) return;
        _updatingGroupPluginMenusToggle = true;
        try { GroupPluginMenusToggle.IsChecked = grouped; }
        finally { _updatingGroupPluginMenusToggle = false; }
    }

    private void OnGroupPluginMenusChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_initializing || _updatingGroupPluginMenusToggle || _disposed || _pluginsClosed || !IsPageLoaded("plugins")) return;
        var grouped = GroupPluginMenusToggle.IsChecked == true;
        if (PluginMenuPreferences.ShouldGroupInExtensions(_settingsService) == grouped) return;
        _settingsService.Set(PluginMenuPreferences.GroupInExtensionsKey, grouped);
        if (_plugins != null && IsPageLoaded("plugins"))
            RenderPlugins();
    }

    private void OnPluginRegistryChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_pluginsClosed && IsPageLoaded("plugins")) RenderPlugins();
    });

    private void OnOpenPlatformClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => OpenExternalUrl(PluginMarketClient.OpenPlatformUrl);

    private static void OpenExternalUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private async void OnImportLocalPluginClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_plugins == null) return;
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null) return;
        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = LocalizationText.Get("导入本地插件"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("MacExplorer Wasm 插件") { Patterns = ["*.mexplug"] }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(path)) return;

        await RunPluginActionAsync(async () =>
        {
            var inspected = _plugins.InspectPackage(path);
            if (!await ConfirmPluginPermissionsAsync(inspected.Manifest)) return;
            var installed = await _plugins.InstallAsync(path, "local");
            if (!_pluginsClosed)
            {
                _pluginTab = PluginSubTab.Installed;
                ShowSuccessToast(PluginUsageGuide.FormatInstallToast(
                    installed.Manifest,
                    PluginMenuPreferences.ShouldGroupInExtensions(_settingsService)));
            }
        });
    }

    private async Task<bool> ConfirmPluginPermissionsAsync(PluginManifest manifest)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return true;
        var perms = FormatPermissions(manifest.Permissions);
        var confirm = new PluginFormDialog(new PluginFormSchema
        {
            Title = LocalizationText.Get("安装插件：{0}", manifest.Name),
            Subtitle = string.IsNullOrWhiteSpace(manifest.Description)
                ? $"{manifest.Id} · v{manifest.Version}"
                : manifest.Description,
            SubmitLabel = LocalizationText.Get("安装"),
            CancelLabel = LocalizationText.Get("取消"),
            Fields =
            [
                new PluginFormField
                {
                    Id = "_info", Type = "note",
                    Label = LocalizationText.Get("插件信息"),
                    Description = $"{LocalizationText.Get("版本")}：{manifest.Version}    {LocalizationText.Get("架构")}：{manifest.Architecture}\n{LocalizationText.Get("所需权限")}：{perms}"
                }
            ]
        });
        var approved = await confirm.ShowDialog<Dictionary<string, JsonElement>?>(owner);
        return approved != null;
    }

    private async Task LoadPluginDiscoverAndListAsync()
    {
        if (_pluginMarket == null || DistributionChannel.IsAppStore) return;
        CancelMarketRequest(ref _marketCts);
        _marketCts = new CancellationTokenSource();
        var listCts = _marketCts;
        CancelMarketRequest(ref _discoverCts);
        _discoverCts = new CancellationTokenSource();
        var discoverCts = _discoverCts;

        _discoverLoading = true;
        _marketLoading = true;
        _marketError = null;
        _marketPage = 0;
        RenderPlugins();

        var clientId = GetOrCreateMarketClientId();
        var listTask = LoadPluginMarketPageAsync(0, reset: true, listCts, clientId);
        var discoverTask = LoadPluginDiscoverAsync(discoverCts, clientId);
        await Task.WhenAll(listTask, discoverTask);
    }

    internal void OpenPluginMarketSearch(string keyword)
    {
        if (DistributionChannel.IsAppStore) return;
        var trimmed = (keyword ?? "").Trim();
        var normalized = Services.Preview.PreviewExtensionHelper.ToSearchKeyword(trimmed);
        if (string.IsNullOrEmpty(normalized) && !string.IsNullOrEmpty(trimmed))
        {
            var candidate = trimmed.TrimStart('.');
            var ext = Path.GetExtension("f." + candidate);
            if (ext.Length > 1) normalized = ext[1..].ToLowerInvariant();
        }
        _pluginTab = PluginSubTab.Discover;
        _marketKeyword = normalized;
        _marketCategory = "all";
        _marketSource = "all";
        _marketSort = "hot";
        _marketFilterRenderKey = null;
        SelectPage("plugins");
        if (_pluginMarket != null)
            _ = LoadPluginMarketListAsync(reset: true);
    }

    private async Task LoadPluginMarketListAsync(bool reset)
    {
        if (_pluginMarket == null || DistributionChannel.IsAppStore || (!reset && _marketLoading)) return;
        CancelMarketRequest(ref _marketCts);
        _marketCts = new CancellationTokenSource();
        var cts = _marketCts;

        _marketLoading = true;
        _marketError = null;
        var pageNumber = reset ? 0 : _marketPage;
        if (reset)
        {
            _marketPage = 0;
            _marketItems.Clear();
            _marketHasMore = false;
        }
        RenderPlugins();

        var clientId = GetOrCreateMarketClientId();
        await LoadPluginMarketPageAsync(pageNumber, reset, cts, clientId);
    }

    private async Task LoadPluginMarketPageAsync(
        int pageNumber,
        bool reset,
        CancellationTokenSource cts,
        string clientId)
    {
        try
        {
            var page = await _pluginMarket!.ListAsync(
                _marketKeyword,
                _marketCategory,
                _marketSource,
                _marketSort,
                pageNumber,
                clientId,
                cts.Token);
            if (_pluginsClosed || cts.IsCancellationRequested || !ReferenceEquals(_marketCts, cts)) return;
            if (reset) _marketItems.Clear();
            _marketItems.AddRange(page.Items ?? []);
            _marketHasMore = page.HasMore;
            _marketTotal = page.Total > 0 ? page.Total : _marketItems.Count;
            if (page.Categories is { Length: > 0 })
                _marketCategories = page.Categories;
            else if (_marketDiscover?.Categories is { Length: > 0 })
                _marketCategories = _marketDiscover.Categories;
            _marketPage = pageNumber + 1;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_pluginsClosed && ReferenceEquals(_marketCts, cts)) _marketError = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_marketCts, cts)) _marketLoading = false;
            if (!_pluginsClosed) Dispatcher.UIThread.Post(RenderPlugins);
        }
    }

    private async Task LoadPluginDiscoverAsync(CancellationTokenSource cts, string clientId)
    {
        try
        {
            var discover = await _pluginMarket!.DiscoverAsync(clientId, cts.Token);
            if (_pluginsClosed || cts.IsCancellationRequested || !ReferenceEquals(_discoverCts, cts)) return;
            _marketDiscover = discover;
            if (_marketCategories.Length == 0 && discover.Categories is { Length: > 0 })
                _marketCategories = discover.Categories;
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            if (ReferenceEquals(_discoverCts, cts)) _discoverLoading = false;
            if (!_pluginsClosed) Dispatcher.UIThread.Post(RenderPlugins);
        }
    }

    private static void CancelMarketRequest(ref CancellationTokenSource? cts)
    {
        var current = cts;
        cts = null;
        if (current == null) return;
        try { current.Cancel(); current.Dispose(); } catch { }
    }

    private async Task<PluginMarketLikeResponse?> TogglePluginLikeAsync(PluginMarketItem item)
    {
        if (_pluginMarket == null || DistributionChannel.IsAppStore) return null;
        try
        {
            var clientId = GetOrCreateMarketClientId();
            var res = await _pluginMarket.ToggleLikeAsync(item.Manifest.Id, clientId, CancellationToken.None);
            ApplyLikeUpdate(res);
            if (!_pluginsClosed) Dispatcher.UIThread.Post(RenderPlugins);
            return res;
        }
        catch (Exception ex)
        {
            if (!_pluginsClosed) PluginStatusText.Text = ex.Message;
            return null;
        }
    }

    private void ApplyLikeUpdate(PluginMarketLikeResponse res)
    {
        for (int i = 0; i < _marketItems.Count; i++)
        {
            if (_marketItems[i].Manifest.Id == res.PluginId)
                _marketItems[i] = _marketItems[i] with { Liked = res.Liked, LikeCount = res.LikeCount };
        }
        if (_marketDiscover != null)
        {
            PluginMarketItem? Patch(PluginMarketItem? x) => x?.Manifest.Id == res.PluginId ? x with { Liked = res.Liked, LikeCount = res.LikeCount } : x;
            _marketDiscover = _marketDiscover with
            {
                Featured = Patch(_marketDiscover.Featured),
                TopUsed = _marketDiscover.TopUsed?.Select(x => Patch(x)!).ToArray(),
                TopLiked = _marketDiscover.TopLiked?.Select(x => Patch(x)!).ToArray()
            };
        }
    }

    private async Task InstallMarketItemAsync(PluginMarketItem item)
    {
        if (_plugins == null || _pluginMarket == null || DistributionChannel.IsAppStore) return;
        var clientId = GetOrCreateMarketClientId();
        await RunPluginActionAsync(async () =>
        {
            if (!await ConfirmPluginPermissionsAsync(item.Manifest)) return;
            var progress = new Progress<double?>(pct =>
            {
                if (_pluginsClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_pluginsClosed)
                        PluginStatusText.Text = pct is { } p
                            ? LocalizationText.Get("正在下载 {0}… {1:0}%", item.Manifest.Name, Math.Clamp(p, 0, 100))
                            : LocalizationText.Get("正在下载 {0}…", item.Manifest.Name);
                });
            });
            var installed = await _pluginMarket.InstallAsync(item, _plugins, progress, clientId, CancellationToken.None);
            if (!_pluginsClosed)
                ShowSuccessToast(PluginUsageGuide.FormatInstallToast(
                    installed.Manifest,
                    PluginMenuPreferences.ShouldGroupInExtensions(_settingsService)));
        });
    }

    private async Task OpenPluginDetailAsync(PluginMarketItem item)
    {
        if (_plugins == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var existing = _plugins.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, item.Manifest.Id, StringComparison.Ordinal));
        var clientId = GetOrCreateMarketClientId();
        var dialog = new PluginDetailDialog(
            item,
            existing,
            DistributionChannel.IsAppStore ? null : InstallMarketItemAsync,
            DistributionChannel.IsAppStore ? null : TogglePluginLikeAsync,
            _pluginMarket == null ? null : (id, ct) => _pluginMarket.GetDetailsAsync(id, clientId, ct),
            FormatPermissions,
            ResolvePluginIconSvg,
            PluginMenuPreferences.ShouldGroupInExtensions(_settingsService));
        await dialog.ShowDialog(owner);
    }

    internal void SetPluginMarketSnapshotForTest(
        PluginManager plugins,
        PluginMarketDiscoverResponse discover,
        IReadOnlyList<PluginMarketItem> items)
    {
        CancelMarketRequest(ref _marketCts);
        CancelMarketRequest(ref _discoverCts);
        _plugins = plugins;
        _pluginTab = PluginSubTab.Discover;
        _marketDiscover = discover;
        _marketItems.Clear();
        _marketItems.AddRange(items);
        _marketTotal = items.Count;
        _marketCategories = discover.Categories ?? [];
        _marketError = null;
        _marketLoading = false;
        _discoverLoading = false;
        RenderPlugins();
    }

    internal void SetPluginMarketListSnapshotForTest(
        PluginManager plugins,
        IReadOnlyList<PluginMarketItem> items,
        PluginMarketCategoryCount[]? categories = null,
        bool hasMore = false,
        int total = 0)
    {
        CancelMarketRequest(ref _marketCts);
        _plugins = plugins;
        _pluginTab = PluginSubTab.Discover;
        _marketItems.Clear();
        _marketItems.AddRange(items);
        _marketHasMore = hasMore;
        _marketTotal = total > 0 ? total : items.Count;
        if (categories != null) _marketCategories = categories;
        _marketError = null;
        _marketLoading = false;
        RenderPlugins();
    }

    internal void SetPluginMarketDiscoverSnapshotForTest(
        PluginManager plugins,
        PluginMarketDiscoverResponse discover)
    {
        CancelMarketRequest(ref _discoverCts);
        _plugins = plugins;
        _pluginTab = PluginSubTab.Discover;
        _marketDiscover = discover;
        if (_marketCategories.Length == 0 && discover.Categories is { Length: > 0 })
            _marketCategories = discover.Categories;
        _discoverLoading = false;
        RenderPlugins();
    }

    internal void ConfigurePluginMarketForTest(PluginManager plugins, PluginMarketClient market)
    {
        _plugins = plugins;
        _pluginMarket = market;
        _pluginTab = PluginSubTab.Discover;
        _marketDiscover = null;
        _marketItems.Clear();
        _marketCategories = [];
        _marketHasMore = false;
        _marketTotal = 0;
        _marketError = null;
        _marketLoading = false;
        _discoverLoading = false;
    }

    private void RenderPlugins()
    {
        if (_plugins == null)
        {
            PluginRows.Children.Clear();
            ResetPluginMarketShell();
            ResetPluginCollectionShell();
            return;
        }

        var externalCount = _plugins.Plugins.Count(p => !p.IsBuiltIn);
        var builtInCount = _plugins.Plugins.Count(p => p.IsBuiltIn);
        var uiCulture = CultureInfo.CurrentUICulture.Name;
        if (_pluginTab == PluginSubTab.Discover &&
            !DistributionChannel.IsAppStore &&
            _pluginMarketChromeActive &&
            string.Equals(_pluginMarketUiCulture, uiCulture, StringComparison.Ordinal) &&
            _pluginMarketExternalCount == externalCount &&
            _pluginMarketBuiltInCount == builtInCount)
        {
            UpdatePluginDiscoverContent();
            return;
        }

        if (_pluginTab != PluginSubTab.Discover &&
            _pluginCollectionChromeActive &&
            _pluginCollectionTab == _pluginTab &&
            _pluginCollectionCardsHost != null &&
            string.Equals(_pluginCollectionUiCulture, uiCulture, StringComparison.Ordinal))
        {
            if (_pluginCollectionExternalCount != externalCount ||
                _pluginCollectionBuiltInCount != builtInCount)
            {
                ReplacePluginCollectionToolbar(externalCount, builtInCount);
                _pluginCollectionExternalCount = externalCount;
                _pluginCollectionBuiltInCount = builtInCount;
            }
            UpdatePluginCollectionContent(_pluginTab == PluginSubTab.BuiltIn);
            return;
        }

        PluginRows.Children.Clear();
        ResetPluginMarketShell();
        ResetPluginCollectionShell();
        var bar = BuildPluginToolbar(externalCount, builtInCount);
        PluginRows.Children.Add(bar);

        if (_pluginTab == PluginSubTab.Discover && !DistributionChannel.IsAppStore)
        {
            InitializePluginDiscoverShell();
            _pluginMarketExternalCount = externalCount;
            _pluginMarketBuiltInCount = builtInCount;
            _pluginMarketUiCulture = uiCulture;
            _pluginMarketChromeActive = true;
            UpdatePluginDiscoverContent();
            return;
        }

        _pluginCollectionChromeActive = true;
        _pluginCollectionTab = _pluginTab;
        _pluginCollectionUiCulture = uiCulture;
        _pluginCollectionExternalCount = externalCount;
        _pluginCollectionBuiltInCount = builtInCount;
        _pluginCollectionToolbar = bar;
        InitializePluginCollectionShell(_pluginTab == PluginSubTab.BuiltIn);
        UpdatePluginCollectionContent(_pluginTab == PluginSubTab.BuiltIn);
    }

    private Grid BuildPluginToolbar(int externalCount, int builtInCount)
    {
        // Top toolbar: Sub-tabs (Discover / Installed / Built-in) + Search & Refresh on Discover
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        _marketSearchButton = null;
        _marketRefreshButton = null;

        var segGrid = new UniformGrid { Rows = 1 };
        if (!DistributionChannel.IsAppStore)
        {
            var discoverBtn = CreateSubTabButton(LocalizationText.Get("plugins.tab.discover"), PluginSubTab.Discover);
            segGrid.Children.Add(discoverBtn);
        }
        var installedLabel = externalCount > 0
            ? $"{LocalizationText.Get("plugins.tab.installed")} ({externalCount})"
            : LocalizationText.Get("plugins.tab.installed");
        segGrid.Children.Add(CreateSubTabButton(installedLabel, PluginSubTab.Installed));

        var builtInLabel = builtInCount > 0
            ? $"{LocalizationText.Get("plugins.tab.builtin")} ({builtInCount})"
            : LocalizationText.Get("plugins.tab.builtin");
        segGrid.Children.Add(CreateSubTabButton(builtInLabel, PluginSubTab.BuiltIn));

        var segBorder = new Border { Classes = { "segmented-control" }, Child = segGrid, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(segBorder, 0);
        bar.Children.Add(segBorder);

        if (_pluginTab == PluginSubTab.Discover && !DistributionChannel.IsAppStore)
        {
            var rightTools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            var searchBox = new TextBox
            {
                Classes = { "plugin-search-input" },
                PlaceholderText = LocalizationText.Get("搜索在线插件…"),
                Text = _marketKeyword,
                Width = 220
            };
            searchBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    _marketKeyword = searchBox.Text?.Trim() ?? "";
                    _ = LoadPluginMarketListAsync(reset: true);
                }
            };
            var searchBtn = new AppButton
            {
                Content = LocalizationText.Get("搜索"),
                Classes = { "secondary", "compact" },
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_marketLoading
            };
            _marketSearchButton = searchBtn;
            searchBtn.Click += (_, _) =>
            {
                _marketKeyword = searchBox.Text?.Trim() ?? "";
                _ = LoadPluginMarketListAsync(reset: true);
            };
            var refreshBtn = new AppButton
            {
                Classes = { "ghost", "compact" },
                Width = 28,
                MinWidth = 28,
                Padding = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_marketLoading && !_discoverLoading,
                Content = new PathIcon { Data = Geometry.Parse(Icons.Refresh), Width = 14, Height = 14 }
            };
            ToolTip.SetTip(refreshBtn, LocalizationText.Get("刷新"));
            _marketRefreshButton = refreshBtn;
            refreshBtn.Click += (_, _) => _ = LoadPluginDiscoverAndListAsync();

            rightTools.Children.Add(searchBox);
            rightTools.Children.Add(searchBtn);
            rightTools.Children.Add(refreshBtn);
            Grid.SetColumn(rightTools, 2);
            bar.Children.Add(rightTools);
        }
        return bar;
    }

    private Button CreateSubTabButton(string label, PluginSubTab target)
    {
        var btn = new Button
        {
            Content = label,
            Classes = { "segment-btn" },
            Padding = new Thickness(12, 0)
        };
        if (_pluginTab == target) btn.Classes.Add("active");
        btn.Click += (_, _) =>
        {
            if (_pluginTab == target) return;
            _pluginTab = target;
            if (target == PluginSubTab.Discover && _marketDiscover == null && _marketItems.Count == 0 && !_marketLoading)
                _ = LoadPluginDiscoverAndListAsync();
            else
                RenderPlugins();
        };
        return btn;
    }

    private void ResetPluginMarketShell()
    {
        _pluginMarketChromeActive = false;
        _pluginMarketUiCulture = "";
        _pluginMarketExternalCount = 0;
        _pluginMarketBuiltInCount = 0;
        _marketHeroHost = null;
        _marketFilterHost = null;
        _marketListHost = null;
        _marketFooterHost = null;
        _marketHeroRenderKey = null;
        _marketFilterRenderKey = null;
        _marketListRenderKey = null;
        _marketSearchButton = null;
        _marketRefreshButton = null;
        _marketMoreButton = null;
    }

    private void ResetPluginCollectionShell()
    {
        _pluginCollectionChromeActive = false;
        _pluginCollectionTab = PluginSubTab.Installed;
        _pluginCollectionUiCulture = "";
        _pluginCollectionExternalCount = 0;
        _pluginCollectionBuiltInCount = 0;
        _pluginCollectionToolbar = null;
        _pluginCollectionHost = null;
        _pluginCollectionCardsHost = null;
        _pluginCollectionEmptyHost = null;
        _pluginCollectionFooterHost = null;
        _pluginCardStates.Clear();
    }

    private void ReplacePluginCollectionToolbar(int externalCount, int builtInCount)
    {
        var toolbar = BuildPluginToolbar(externalCount, builtInCount);
        var index = _pluginCollectionToolbar == null
            ? -1
            : PluginRows.Children.IndexOf(_pluginCollectionToolbar);
        if (index >= 0)
        {
            PluginRows.Children.RemoveAt(index);
            PluginRows.Children.Insert(index, toolbar);
        }
        else
        {
            PluginRows.Children.Insert(0, toolbar);
        }
        _pluginCollectionToolbar = toolbar;
    }

    private void InitializePluginCollectionShell(bool builtInOnly)
    {
        _pluginCollectionCardsHost = new StackPanel { Spacing = 14 };
        _pluginCollectionEmptyHost = new StackPanel
        {
            Children = { BuildPluginCollectionEmptyState(builtInOnly) }
        };
        _pluginCollectionFooterHost = new StackPanel
        {
            Children = { BuildQuickImportFooter() }
        };
        _pluginCollectionHost = new StackPanel
        {
            Spacing = 14,
            Children =
            {
                _pluginCollectionCardsHost,
                _pluginCollectionEmptyHost,
                _pluginCollectionFooterHost
            }
        };
        PluginRows.Children.Add(_pluginCollectionHost);
    }

    private void InitializePluginDiscoverShell()
    {
        var shell = new StackPanel { Spacing = 14 };
        _marketHeroHost = new StackPanel { Spacing = 14 };
        _marketFilterHost = new StackPanel();
        _marketListHost = new StackPanel { Spacing = 14 };
        _marketFooterHost = new StackPanel { Children = { BuildQuickImportFooter() } };
        shell.Children.Add(_marketHeroHost);
        shell.Children.Add(_marketFilterHost);
        shell.Children.Add(_marketListHost);
        shell.Children.Add(_marketFooterHost);
        PluginRows.Children.Add(shell);
    }

    private void UpdatePluginMarketToolbarState()
    {
        if (_marketSearchButton != null) _marketSearchButton.IsEnabled = !_marketLoading;
        if (_marketRefreshButton != null) _marketRefreshButton.IsEnabled = !_marketLoading && !_discoverLoading;
    }

    private void UpdatePluginDiscoverContent()
    {
        if (_plugins == null ||
            _marketHeroHost == null ||
            _marketFilterHost == null ||
            _marketListHost == null ||
            _marketFooterHost == null)
            return;

        UpdatePluginMarketToolbarState();
        var installedMap = _plugins.Plugins.ToDictionary(p => p.Manifest.Id, StringComparer.Ordinal);
        bool showingOverview = string.IsNullOrWhiteSpace(_marketKeyword) && _marketCategory == "all" && _marketSource == "all";

        if (showingOverview && _marketDiscover != null)
        {
            var heroKey = BuildPluginMarketHeroKey(installedMap);
            if (!string.Equals(heroKey, _marketHeroRenderKey, StringComparison.Ordinal))
            {
                RebuildPluginMarketHero(installedMap);
                _marketHeroRenderKey = heroKey;
            }
            _marketHeroHost.IsVisible = true;
        }
        else
        {
            _marketHeroHost.IsVisible = false;
        }

        var filterKey = BuildPluginMarketFilterKey();
        if (!string.Equals(filterKey, _marketFilterRenderKey, StringComparison.Ordinal))
        {
            _marketFilterHost.Children.Clear();
            _marketFilterHost.Children.Add(BuildFilterAndSortBar());
            _marketFilterRenderKey = filterKey;
        }
        _marketFilterHost.IsVisible = _marketItems.Count > 0 || _marketDiscover != null || _marketCategories.Length > 0;

        var listKey = BuildPluginMarketListKey(installedMap);
        if (!string.Equals(listKey, _marketListRenderKey, StringComparison.Ordinal))
        {
            RebuildPluginMarketList(installedMap);
            _marketListRenderKey = listKey;
        }
        _marketFooterHost.IsVisible =
            _marketItems.Count > 0 ||
            _marketDiscover != null ||
            !string.IsNullOrWhiteSpace(_marketError) ||
            (!_marketLoading && !_discoverLoading);
        UpdatePluginMarketMoreButton();
    }

    private void RebuildPluginMarketHero(Dictionary<string, InstalledPlugin> installedMap)
    {
        if (_marketHeroHost == null || _marketDiscover == null) return;
        _marketHeroHost.Children.Clear();

        var weekHeader = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(2, 2, 0, -4) };
        weekHeader.Children.Add(new TextBlock
        {
            Text = LocalizationText.Get("本周精选"),
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        weekHeader.Children.Add(new TextBlock
        {
            Text = FormatDisplayDate(_marketDiscover.WeekDate),
            Classes = { "settings-description" },
            LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center
        });
        _marketHeroHost.Children.Add(weekHeader);

        if (_marketDiscover.Featured is { } featured)
            _marketHeroHost.Children.Add(BuildFeaturedHeroCard(featured, installedMap));

        var topUsed = _marketDiscover.TopUsed ?? [];
        var topLiked = _marketDiscover.TopLiked ?? [];
        if (topUsed.Length > 0 || topLiked.Length > 0)
        {
            var boardsGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 12
            };
            var usedCard = BuildLeaderboardCard(LocalizationText.Get("用的人最多"), LocalizationText.Get("MacExplorer 热门"), topUsed, installedMap, showLikes: false);
            var likedCard = BuildLeaderboardCard(LocalizationText.Get("最受好评"), LocalizationText.Get("社区用户点赞"), topLiked, installedMap, showLikes: true);
            Grid.SetColumn(usedCard, 0);
            Grid.SetColumn(likedCard, 1);
            boardsGrid.Children.Add(usedCard);
            boardsGrid.Children.Add(likedCard);
            _marketHeroHost.Children.Add(boardsGrid);
        }
    }

    private void RebuildPluginMarketList(Dictionary<string, InstalledPlugin> installedMap)
    {
        if (_marketListHost == null) return;
        _marketListHost.Children.Clear();
        _marketMoreButton = null;

        if (!string.IsNullOrWhiteSpace(_marketError) && _marketItems.Count > 0)
            _marketListHost.Children.Add(BuildPluginMarketErrorGroup(_marketError));

        if (_marketItems.Count == 0)
        {
            if (_marketLoading)
            {
                _marketListHost.Children.Add(new TextBlock
                {
                    Text = LocalizationText.Get("正在加载 MacExplorer 插件市场…"),
                    Classes = { "settings-description" },
                    Margin = new Thickness(4, 10)
                });
                return;
            }

            if (!string.IsNullOrWhiteSpace(_marketError))
            {
                _marketListHost.Children.Add(BuildPluginMarketErrorGroup(_marketError));
                return;
            }

            var emptyStack = new StackPanel { Spacing = 8 };
            emptyStack.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("暂无匹配的在线插件，可调整筛选条件或导入本地 .mexplug 插件包。"),
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
            _marketListHost.Children.Add(new Border { Padding = new Thickness(16, 14), Classes = { "settings-group" }, Child = emptyStack });
            return;
        }

        var sectionTitle = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(2, 0, 0, -4) };
        sectionTitle.Children.Add(new TextBlock
        {
            Text = PluginMarketClient.CategoryLabel(_marketCategory),
            FontSize = 14,
            LineHeight = 20,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        sectionTitle.Children.Add(new TextBlock
        {
            Text = _marketTotal.ToString(),
            Classes = { "settings-description" },
            LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center
        });
        _marketListHost.Children.Add(sectionTitle);

        // 2-column card grid fits cleanly inside Settings pane width (680-980px) without cramping.
        var cardsGrid = new Grid { RowSpacing = 12, ColumnSpacing = 12 };
        int cols = 2;
        for (int c = 0; c < cols; c++)
            cardsGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        int rows = (_marketItems.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
            cardsGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (int i = 0; i < _marketItems.Count; i++)
        {
            var card = BuildMarketPluginCard(_marketItems[i], installedMap);
            Grid.SetRow(card, i / cols);
            Grid.SetColumn(card, i % cols);
            cardsGrid.Children.Add(card);
        }
        _marketListHost.Children.Add(cardsGrid);

        if (_marketHasMore)
        {
            var moreBtn = new AppButton
            {
                Classes = { "secondary", "compact" },
                HorizontalAlignment = HorizontalAlignment.Center
            };
            moreBtn.Click += (_, _) => _ = LoadPluginMarketListAsync(reset: false);
            _marketMoreButton = moreBtn;
            _marketListHost.Children.Add(moreBtn);
        }
    }

    private Control BuildPluginMarketErrorGroup(string error)
    {
        var errStack = new StackPanel { Spacing = 8 };
        errStack.Children.Add(new TextBlock
        {
            Text = LocalizationText.Get("无法加载插件市场：{0}", error),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var retry = new AppButton { Content = LocalizationText.Get("重试"), Classes = { "secondary", "compact" } };
        retry.Click += (_, _) => _ = LoadPluginDiscoverAndListAsync();
        var openWeb = new AppButton { Content = LocalizationText.Get("访问 MacExplorer开放平台 ↗"), Classes = { "ghost", "compact" } };
        openWeb.Click += (_, _) => OpenExternalUrl(PluginMarketClient.OpenPlatformUrl);
        btnRow.Children.Add(retry);
        btnRow.Children.Add(openWeb);
        errStack.Children.Add(btnRow);
        return new Border { Padding = new Thickness(16, 14), Classes = { "settings-group" }, Child = errStack };
    }

    private void UpdatePluginMarketMoreButton()
    {
        if (_marketMoreButton == null) return;
        _marketMoreButton.Content = _marketLoading ? LocalizationText.Get("正在加载…") : LocalizationText.Get("加载更多");
        _marketMoreButton.IsEnabled = !_marketLoading;
    }

    private string BuildPluginMarketHeroKey(Dictionary<string, InstalledPlugin> installedMap)
    {
        if (_marketDiscover == null) return "";
        var key = new StringBuilder(512);
        key.Append("hero|").Append(_marketDiscover.WeekDate ?? "");
        key.Append("|f:");
        AppendPluginMarketItemKey(key, _marketDiscover.Featured, installedMap);
        key.Append("|u:");
        foreach (var item in _marketDiscover.TopUsed ?? [])
            AppendPluginMarketItemKey(key, item, installedMap);
        key.Append("|l:");
        foreach (var item in _marketDiscover.TopLiked ?? [])
            AppendPluginMarketItemKey(key, item, installedMap);
        return key.ToString();
    }

    private string BuildPluginMarketFilterKey()
    {
        var key = new StringBuilder(128);
        key.Append(_marketKeyword).Append('|')
            .Append(_marketCategory).Append('|')
            .Append(_marketSource).Append('|')
            .Append(_marketSort).Append('|')
            .Append(_marketTotal);
        foreach (var category in _marketCategories)
            key.Append('|').Append(category.Key).Append(':').Append(category.Count);
        return key.ToString();
    }

    private string BuildPluginMarketListKey(Dictionary<string, InstalledPlugin> installedMap)
    {
        var key = new StringBuilder(2048);
        key.Append(_marketCategory).Append('|')
            .Append(_marketTotal).Append('|')
            .Append(_marketHasMore ? '1' : '0').Append('|')
            .Append(_marketItems.Count == 0 && _marketLoading ? "loading" : "ready").Append('|')
            .Append(_marketError ?? "");
        foreach (var item in _marketItems)
            AppendPluginMarketItemKey(key, item, installedMap);
        return key.ToString();
    }

    private static void AppendPluginMarketItemKey(
        StringBuilder key,
        PluginMarketItem? item,
        Dictionary<string, InstalledPlugin> installedMap)
    {
        if (item == null)
        {
            key.Append("<null>;");
            return;
        }

        var manifest = item.Manifest;
        key.Append(manifest.Id).Append('\u001f')
            .Append(manifest.Name).Append('\u001f')
            .Append(manifest.Version).Append('\u001f')
            .Append(manifest.Icon).Append('\u001f')
            .Append(item.IconUrl ?? "").Append('\u001f')
            .Append(item.EffectivePublisher).Append('\u001f')
            .Append(item.IsOfficial ? '1' : '0').Append('\u001f')
            .Append(item.ReviewStatus ?? "").Append('\u001f')
            .Append(item.EffectiveCategory).Append('\u001f')
            .Append(item.EffectiveSummary).Append('\u001f')
            .Append(item.InstallCount).Append('\u001f')
            .Append(item.LikeCount).Append('\u001f')
            .Append(item.Liked ? '1' : '0').Append('\u001f');
        if (installedMap.TryGetValue(manifest.Id, out var installed))
            key.Append(installed.Manifest.Version).Append(installed.IsBuiltIn ? ":builtin" : ":external");
        key.Append(';');
    }

    private Control BuildFeaturedHeroCard(PluginMarketItem item, Dictionary<string, InstalledPlugin> installedMap)
    {
        var m = item.Manifest;
        installedMap.TryGetValue(m.Id, out var existing);

        var stack = new StackPanel { Spacing = 12 };
        var badge = new Border
        {
            Classes = { "plugin-hero-badge" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = new TextBlock { Text = LocalizationText.Get("今日推荐"), LineHeight = 16, VerticalAlignment = VerticalAlignment.Center }
        };
        stack.Children.Add(badge);

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
        var iconBox = CreatePluginIconBox(m.Icon, 48, 22, item.IconUrl, isAlive: () => !_pluginsClosed);
        iconBox.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(iconBox, 0);

        var titleCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        titleCol.Children.Add(new TextBlock
        {
            Text = m.Name,
            FontSize = 18,
            LineHeight = 24,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        titleCol.Children.Add(BuildPublisherBadge(item.EffectivePublisher, item.IsOfficial, item.ReviewStatus));
        Grid.SetColumn(titleCol, 1);
        header.Children.Add(iconBox);
        header.Children.Add(titleCol);
        stack.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(item.EffectiveSummary))
        {
            stack.Children.Add(new TextBlock
            {
                Text = item.EffectiveSummary,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 3,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        }

        // Metrics row: Active / Category / Version — shared 2-row grid keeps CJK and Latin rows aligned.
        var metrics = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            ColumnSpacing = 28,
            RowSpacing = 2,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AddHeroMetric(metrics, 0, PluginMarketClient.FormatCount(item.InstallCount), LocalizationText.Get("在用"));
        AddHeroMetric(metrics, 1, PluginMarketClient.CategoryLabel(item.EffectiveCategory), LocalizationText.Get("类型"));
        AddHeroMetric(metrics, 2, $"v{m.Version}", LocalizationText.Get("版本"));
        stack.Children.Add(metrics);

        // Action buttons: Install + Details + Like
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var installHeroBtn = CreateInstallActionButton(item, existing, primary: true);
        installHeroBtn.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(installHeroBtn);

        var detailBtn = new AppButton
        {
            Content = LocalizationText.Get("详情"),
            Classes = { "secondary", "compact" },
            VerticalAlignment = VerticalAlignment.Center
        };
        detailBtn.Click += async (_, _) => await OpenPluginDetailAsync(item);
        actions.Children.Add(detailBtn);
        var likeHeroBtn = CreateLikeButton(item);
        likeHeroBtn.VerticalAlignment = VerticalAlignment.Center;
        actions.Children.Add(likeHeroBtn);
        stack.Children.Add(actions);

        return new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(18, 16),
            Child = stack
        };
    }

    private static void AddHeroMetric(Grid grid, int column, string value, string label)
    {
        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 15,
            LineHeight = 22,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var labelText = new TextBlock
        {
            Text = label,
            Classes = { "settings-description" },
            FontSize = 11,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(valueText, 0);
        Grid.SetColumn(valueText, column);
        Grid.SetRow(labelText, 1);
        Grid.SetColumn(labelText, column);
        grid.Children.Add(valueText);
        grid.Children.Add(labelText);
    }

    private Control BuildLeaderboardCard(
        string title,
        string subtitle,
        PluginMarketItem[] items,
        Dictionary<string, InstalledPlugin> installedMap,
        bool showLikes)
    {
        var stack = new StackPanel { Spacing = 8 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 0, 4) };
        head.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 14,
            LineHeight = 20,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        head.Children.Add(new TextBlock
        {
            Text = subtitle,
            Classes = { "settings-description" },
            LineHeight = 18,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(head);

        if (items.Length == 0)
        {
            stack.Children.Add(new TextBlock { Text = LocalizationText.Get("暂无榜单数据"), Classes = { "settings-description" } });
        }
        else
        {
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                installedMap.TryGetValue(item.Manifest.Id, out var existing);
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("20,Auto,*,Auto"), ColumnSpacing = 10 };

                var rank = new TextBlock
                {
                    Text = (i + 1).ToString(),
                    Classes = { "settings-description" },
                    LineHeight = 16,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                var icon = CreatePluginIconBox(item.Manifest.Icon, 32, 16, item.IconUrl, isAlive: () => !_pluginsClosed);
                icon.VerticalAlignment = VerticalAlignment.Center;

                var info = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var nameBtn = new Button
                {
                    Classes = { "plugin-title-link" },
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Content = new TextBlock
                    {
                        Text = item.Manifest.Name,
                        FontSize = 13,
                        LineHeight = 18,
                        FontWeight = FontWeight.Medium,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    }
                };
                nameBtn.Click += async (_, _) => await OpenPluginDetailAsync(item);
                info.Children.Add(nameBtn);

                if (showLikes)
                {
                    var subRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                    subRow.Children.Add(new PathIcon
                    {
                        Data = Geometry.Parse(Icons.HeartFilled),
                        Width = 10,
                        Height = 10,
                        Classes = { "plugin-meta-icon" },
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    subRow.Children.Add(new TextBlock
                    {
                        Text = $"{PluginMarketClient.FormatCount(item.LikeCount)} · {PluginMarketClient.CategoryLabel(item.EffectiveCategory)}",
                        Classes = { "settings-description" },
                        FontSize = 11,
                        LineHeight = 16,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    info.Children.Add(subRow);
                }
                else
                {
                    info.Children.Add(new TextBlock
                    {
                        Text = $"{PluginMarketClient.CategoryLabel(item.EffectiveCategory)} · {PluginMarketClient.FormatCount(item.InstallCount)} {LocalizationText.Get("人在用")}",
                        Classes = { "settings-description" },
                        FontSize = 11,
                        LineHeight = 16,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                }

                var action = CreateInstallActionButton(item, existing, primary: false);
                action.VerticalAlignment = VerticalAlignment.Center;

                Grid.SetColumn(rank, 0);
                Grid.SetColumn(icon, 1);
                Grid.SetColumn(info, 2);
                Grid.SetColumn(action, 3);
                row.Children.Add(rank);
                row.Children.Add(icon);
                row.Children.Add(info);
                row.Children.Add(action);
                stack.Children.Add(row);
            }
        }

        return new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(16, 14),
            Child = stack
        };
    }

    private Control BuildFilterAndSortBar()
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };

        var pills = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 4,
            LineSpacing = 4,
            VerticalAlignment = VerticalAlignment.Center
        };
        var categoryEntries = _marketCategories.Length > 0
            ? _marketCategories
            : [
                new PluginMarketCategoryCount("all", _marketTotal),
                new PluginMarketCategoryCount("files", 0),
                new PluginMarketCategoryCount("media", 0),
                new PluginMarketCategoryCount("document", 0),
                new PluginMarketCategoryCount("dev", 0),
                new PluginMarketCategoryCount("ai", 0),
                new PluginMarketCategoryCount("network", 0)
            ];

        foreach (var cat in categoryEntries)
        {
            if (cat.Key != "all" && cat.Count == 0 && _marketCategories.Length > 0 && _marketCategory != cat.Key)
                continue;
            var key = cat.Key;
            var label = cat.Count > 0 ? $"{PluginMarketClient.CategoryLabel(key)} {cat.Count}" : PluginMarketClient.CategoryLabel(key);
            var chip = new Button
            {
                Content = label,
                Classes = { "plugin-category-chip" }
            };
            if (string.Equals(_marketCategory, key, StringComparison.OrdinalIgnoreCase))
                chip.Classes.Add("active");
            chip.Click += (_, _) =>
            {
                if (_marketCategory == key) return;
                _marketCategory = key;
                _ = LoadPluginMarketListAsync(reset: true);
            };
            pills.Children.Add(chip);
        }
        Grid.SetColumn(pills, 0);
        row.Children.Add(pills);

        var selects = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var sourceCombo = new AppComboBox { Width = 116, Classes = { "compact", "plugin-filter-combo" } };
        sourceCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("来源：全部"), Tag = "all" });
        sourceCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("官方社区"), Tag = "official" });
        sourceCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("第三方"), Tag = "community" });
        sourceCombo.SelectedIndex = _marketSource switch { "official" => 1, "community" => 2, _ => 0 };
        sourceCombo.SelectionChanged += (_, _) =>
        {
            if (sourceCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string s && s != _marketSource)
            {
                _marketSource = s;
                _ = LoadPluginMarketListAsync(reset: true);
            }
        };

        var sortCombo = new AppComboBox { Width = 116, Classes = { "compact", "plugin-filter-combo" } };
        sortCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("排序：最热"), Tag = "hot" });
        sortCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("最受好评"), Tag = "likes" });
        sortCombo.Items.Add(new ComboBoxItem { Content = LocalizationText.Get("最新发布"), Tag = "latest" });
        sortCombo.SelectedIndex = _marketSort switch { "likes" => 1, "latest" => 2, _ => 0 };
        sortCombo.SelectionChanged += (_, _) =>
        {
            if (sortCombo.SelectedItem is ComboBoxItem ci && ci.Tag is string s && s != _marketSort)
            {
                _marketSort = s;
                _ = LoadPluginMarketListAsync(reset: true);
            }
        };

        selects.Children.Add(sourceCombo);
        selects.Children.Add(sortCombo);
        Grid.SetColumn(selects, 1);
        row.Children.Add(selects);

        return row;
    }

    private Control BuildMarketPluginCard(PluginMarketItem item, Dictionary<string, InstalledPlugin> installedMap)
    {
        var m = item.Manifest;
        installedMap.TryGetValue(m.Id, out var existing);

        var body = new StackPanel { Spacing = 10 };

        // Top row: icon + title/author + install button
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        var icon = CreatePluginIconBox(m.Icon, 38, 18, item.IconUrl, isAlive: () => !_pluginsClosed);
        icon.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(icon, 0);

        var titleCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleBtn = new Button
        {
            Classes = { "plugin-title-link" },
            HorizontalAlignment = HorizontalAlignment.Left,
            Content = new TextBlock
            {
                Text = m.Name,
                FontSize = 14,
                LineHeight = 20,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            }
        };
        titleBtn.Click += async (_, _) => await OpenPluginDetailAsync(item);
        titleCol.Children.Add(titleBtn);
        titleCol.Children.Add(BuildPublisherBadge(item.EffectivePublisher, item.IsOfficial, item.ReviewStatus));
        Grid.SetColumn(titleCol, 1);

        var installBtn = CreateInstallActionButton(item, existing, primary: false);
        installBtn.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(installBtn, 2);

        top.Children.Add(icon);
        top.Children.Add(titleCol);
        top.Children.Add(installBtn);
        body.Children.Add(top);

        // Middle description (2 lines)
        body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(item.EffectiveSummary) ? LocalizationText.Get("暂无插件说明") : item.EffectiveSummary,
            Classes = { "settings-description" },
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            MinHeight = 36,
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        // Footer meta row: Category · Active · Heart Like · Version + Details trigger
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var metaRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, VerticalAlignment = VerticalAlignment.Center };
        metaRow.Children.Add(new TextBlock
        {
            Text = PluginMarketClient.CategoryLabel(item.EffectiveCategory),
            Classes = { "settings-description" },
            FontSize = 11,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center
        });
        metaRow.Children.Add(CreateInlineIconMetric(Icons.People, PluginMarketClient.FormatCount(item.InstallCount)));
        metaRow.Children.Add(CreateLikeButton(item, compactGhost: true));
        metaRow.Children.Add(new TextBlock
        {
            Text = $"v{m.Version}",
            Classes = { "settings-description" },
            FontSize = 11,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center
        });

        var detailsLink = new AppButton
        {
            Classes = { "plugin-inline-action" },
            Content = new TextBlock
            {
                Text = LocalizationText.Get("详情"),
                FontSize = 11,
                LineHeight = 16,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        detailsLink.Click += async (_, _) => await OpenPluginDetailAsync(item);

        Grid.SetColumn(metaRow, 0);
        Grid.SetColumn(detailsLink, 1);
        footer.Children.Add(metaRow);
        footer.Children.Add(detailsLink);
        body.Children.Add(footer);

        return new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(14, 12),
            Child = body
        };
    }

    private Control BuildQuickImportFooter()
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = LocalizationText.Get("已有想装的插件包，或想自己开发插件？"),
            Classes = { "settings-label" },
            FontWeight = FontWeight.Medium
        });
        left.Children.Add(new TextBlock
        {
            Text = LocalizationText.Get("支持直接导入本地 .mexplug 包，或前往 MacExplorer开放平台 下载插件、查阅文档与 SDK。"),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        var docsBtn = new AppButton { Content = LocalizationText.Get("开发文档 ↗"), Classes = { "ghost", "compact" }, VerticalAlignment = VerticalAlignment.Center };
        docsBtn.Click += (_, _) => OpenExternalUrl(PluginMarketClient.OpenPlatformDocsUrl);
        var sdkBtn = new AppButton { Content = LocalizationText.Get("下载 SDK ↗"), Classes = { "ghost", "compact" }, VerticalAlignment = VerticalAlignment.Center };
        sdkBtn.Click += (_, _) => OpenExternalUrl(PluginMarketClient.OpenPlatformSdkUrl);
        var importBtn = new AppButton { Content = LocalizationText.Get("导入本地包"), Classes = { "primary", "compact" }, VerticalAlignment = VerticalAlignment.Center };
        importBtn.Click += OnImportLocalPluginClick;

        right.Children.Add(docsBtn);
        right.Children.Add(sdkBtn);
        right.Children.Add(importBtn);

        Grid.SetColumn(left, 0);
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);

        return new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(16, 12),
            Child = grid
        };
    }

    private Control BuildPluginCollectionEmptyState(bool builtInOnly)
    {
        var emptyStack = new StackPanel { Spacing = 8 };
        emptyStack.Children.Add(new TextBlock
        {
            Text = builtInOnly
                ? LocalizationText.Get("当前没有内置插件。")
                : LocalizationText.Get("尚未安装任何外部插件。你可以去「发现」浏览插件市场，或点击右上角导入本地 .mexplug 文件。"),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        if (!builtInOnly && !DistributionChannel.IsAppStore)
        {
            var goDiscover = new AppButton
            {
                Content = LocalizationText.Get("前往发现页"),
                Classes = { "secondary", "compact" },
                HorizontalAlignment = HorizontalAlignment.Left
            };
            goDiscover.Click += (_, _) =>
            {
                _pluginTab = PluginSubTab.Discover;
                if (_marketDiscover == null && _marketItems.Count == 0 && !_marketLoading)
                    _ = LoadPluginDiscoverAndListAsync();
                else
                    RenderPlugins();
            };
            emptyStack.Children.Add(goDiscover);
        }
        return new Border { Padding = new Thickness(16, 14), Classes = { "settings-group" }, Child = emptyStack };
    }

    private void UpdatePluginCollectionContent(bool builtInOnly)
    {
        if (_plugins == null ||
            _pluginCollectionCardsHost == null ||
            _pluginCollectionEmptyHost == null)
            return;

        var list = _plugins.Plugins.Where(p => p.IsBuiltIn == builtInOnly).ToList();
        var activeIds = new HashSet<string>(list.Select(p => p.Manifest.Id), StringComparer.Ordinal);
        foreach (var staleId in _pluginCardStates.Keys.Where(id => !activeIds.Contains(id)).ToList())
        {
            var stale = _pluginCardStates[staleId];
            _pluginCollectionCardsHost.Children.Remove(stale.Card);
            _pluginCardStates.Remove(staleId);
        }

        if (list.Count == 0)
        {
            _pluginCollectionCardsHost.IsVisible = false;
            _pluginCollectionEmptyHost.IsVisible = true;
            return;
        }

        _pluginCollectionCardsHost.IsVisible = true;
        _pluginCollectionEmptyHost.IsVisible = false;
        var orderedCards = new List<Control>(list.Count);
        foreach (var plugin in list)
        {
            var pluginId = plugin.Manifest.Id;
            if (!_pluginCardStates.TryGetValue(pluginId, out var state))
            {
                state = CreatePluginCard(plugin);
                _pluginCardStates[pluginId] = state;
            }
            else
            {
                UpdatePluginCard(state, plugin);
            }
            orderedCards.Add(state.Card);
        }
        AlignPluginCardOrder(orderedCards);
    }

    private void AlignPluginCardOrder(IReadOnlyList<Control> orderedCards)
    {
        if (_pluginCollectionCardsHost == null) return;
        var children = _pluginCollectionCardsHost.Children;
        for (int i = 0; i < orderedCards.Count; i++)
        {
            var target = orderedCards[i];
            if (i < children.Count && ReferenceEquals(children[i], target)) continue;
            var currentIndex = children.IndexOf(target);
            if (currentIndex >= 0) children.RemoveAt(currentIndex);
            children.Insert(Math.Min(i, children.Count), target);
        }
        while (children.Count > orderedCards.Count)
            children.RemoveAt(children.Count - 1);
    }

    private PluginCardState CreatePluginCard(InstalledPlugin plugin)
    {
        var pluginId = plugin.Manifest.Id;
        var headerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12 };
        var details = new StackPanel { Spacing = 3 };
        var toggle = new ToggleSwitch
        {
            Classes = { "compact" },
            IsChecked = plugin.Enabled,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(details, 1);
        Grid.SetColumn(toggle, 2);
        headerGrid.Children.Add(details);
        headerGrid.Children.Add(toggle);

        var actionRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(52, 6, 0, 0)
        };
        var cardBody = new StackPanel { Spacing = 4, Children = { headerGrid, actionRow } };
        var card = new Border
        {
            Padding = new Thickness(16, 12),
            Child = cardBody,
            Classes = { "settings-group" }
        };
        var state = new PluginCardState(card, headerGrid, toggle, details, actionRow);
        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (state.Updating || _plugins == null) return;
            var targetState = toggle.IsChecked == true;
            var current = _plugins.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
            if (current != null && targetState != current.Enabled)
                await RunPluginActionAsync(() => _plugins.SetEnabledAsync(pluginId, targetState));
        };
        UpdatePluginCard(state, plugin);
        return state;
    }

    private void UpdatePluginCard(PluginCardState state, InstalledPlugin plugin)
    {
        if (state.Toggle.IsChecked != plugin.Enabled)
        {
            state.Updating = true;
            try { state.Toggle.IsChecked = plugin.Enabled; }
            finally { state.Updating = false; }
        }

        var iconKey = $"{plugin.Manifest.Icon}\u001f{plugin.IconPath}";
        if (!string.Equals(state.IconKey, iconKey, StringComparison.Ordinal))
        {
            var icon = CreatePluginIconBox(plugin.Manifest.Icon, 40, 18, null, plugin.IconPath);
            icon.VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(icon, 0);
            if (state.Icon != null)
            {
                var oldIndex = state.Header.Children.IndexOf(state.Icon);
                if (oldIndex >= 0) state.Header.Children.RemoveAt(oldIndex);
            }
            state.Header.Children.Insert(0, icon);
            state.Icon = icon;
            state.IconKey = iconKey;
        }

        var contentKey = BuildPluginCardContentKey(plugin, PluginMenuPreferences.ShouldGroupInExtensions(_settingsService));
        if (string.Equals(state.ContentKey, contentKey, StringComparison.Ordinal)) return;
        state.Details.Children.Clear();
        PopulatePluginCardDetails(state.Details, plugin);
        state.Actions.Children.Clear();
        PopulatePluginCardActions(state.Actions, plugin);
        state.ContentKey = contentKey;
    }

    private static string BuildPluginCardContentKey(InstalledPlugin plugin, bool groupedInExtensions)
    {
        var key = new StringBuilder(256);
        key.Append(plugin.Manifest.Name).Append('\u001f')
            .Append(plugin.Manifest.Version).Append('\u001f')
            .Append(plugin.Manifest.Developer ?? "").Append('\u001f')
            .Append(plugin.Manifest.Description ?? "").Append('\u001f')
            .Append(plugin.Source).Append('\u001f')
            .Append(plugin.IsBuiltIn ? '1' : '0').Append('\u001f')
            .Append(plugin.Status).Append('\u001f')
            .Append(plugin.Running ? '1' : '0').Append('\u001f')
            .Append(plugin.BackgroundRunning ? '1' : '0').Append('\u001f')
            .Append(plugin.LastError ?? "").Append('\u001f')
            .Append(plugin.SupportedTypes).Append('\u001f')
            .Append(groupedInExtensions ? '1' : '0').Append('\u001f')
            .Append(CultureInfo.CurrentUICulture.Name).Append('\u001f')
            .Append(plugin.Manifest.Contributions?.SidebarItems?.Length ?? 0).Append('\u001f')
            .Append(plugin.Manifest.Contributions?.ContextMenus?.Length ?? 0).Append('\u001f')
            .Append(plugin.Manifest.Contributions?.FileDecorations != null ? '1' : '0').Append('\u001f')
            .Append(plugin.Manifest.SettingsSchema != null ? '1' : '0').Append('\u001f');
        if (plugin.Manifest.Permissions is { Length: > 0 } permissions)
            key.Append(string.Join('\u001e', permissions));
        return key.ToString();
    }

    private static string GetPluginDisplayName(InstalledPlugin plugin)
        => plugin.Manifest.Id == PluginManager.BuiltInId
            ? LocalizationText.Get("ui.367")
            : plugin.Manifest.Name;

    private static string GetPluginSourceLabel(InstalledPlugin plugin)
        => plugin.IsBuiltIn
            ? LocalizationText.Get("内置")
            : plugin.Source == "market" ? LocalizationText.Get("插件市场") : LocalizationText.Get("本地导入");

    private void PopulatePluginCardDetails(StackPanel details, InstalledPlugin plugin)
    {
        var pluginId = plugin.Manifest.Id;
        var displayName = GetPluginDisplayName(plugin);
        var sourceLabel = GetPluginSourceLabel(plugin);
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        nameLine.Children.Add(new TextBlock
        {
            Text = displayName,
            Classes = { "settings-label" },
            LineHeight = 20,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        var isOfficial = plugin.IsBuiltIn || string.Equals(plugin.Manifest.Developer, PluginMarketClient.OfficialCommunityName, StringComparison.Ordinal);
        var publisher = isOfficial ? PluginMarketClient.OfficialCommunityName : (string.IsNullOrWhiteSpace(plugin.Manifest.Developer) ? sourceLabel : plugin.Manifest.Developer);
        nameLine.Children.Add(BuildPublisherBadge(publisher, isOfficial, isOfficial ? "official" : "approved"));
        details.Children.Add(nameLine);

        details.Children.Add(new TextBlock
        {
            Text = $"v{plugin.Manifest.Version} · {sourceLabel} · {plugin.Status}",
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(plugin.Manifest.Description) && pluginId != PluginManager.BuiltInId)
        {
            details.Children.Add(new TextBlock
            {
                Text = plugin.Manifest.Description,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
        }
        var usage = PluginUsageGuide.Build(
            plugin.Manifest,
            PluginMenuPreferences.ShouldGroupInExtensions(_settingsService));
        var usageText = new TextBlock
        {
            Text = LocalizationText.Get("plugins.usage.card_prefix", usage.ShortSummary),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap,
            MaxLines = 2,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTip.SetTip(usageText, usage.ShortSummary);
        details.Children.Add(usageText);
        if (plugin.Manifest.Permissions is { Length: > 0 } perms && !plugin.IsBuiltIn)
        {
            details.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("权限：") + FormatPermissions(perms),
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
        }
        if (plugin.LastError is { } error)
        {
            details.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("最近错误：") + error,
                TextWrapping = TextWrapping.Wrap
            });
        }
    }

    private void PopulatePluginCardActions(StackPanel actionRow, InstalledPlugin plugin)
    {
        var plugins = _plugins;
        if (plugins == null) return;
        var pluginId = plugin.Manifest.Id;
        var displayName = GetPluginDisplayName(plugin);
        if (plugin.Manifest.SettingsSchema is { } settingsSchema)
        {
            var configBtn = new AppButton { Content = LocalizationText.Get("配置"), Classes = { "secondary", "compact" } };
            configBtn.Click += async (_, _) => await OpenPluginSettingsAsync(pluginId, settingsSchema);
            actionRow.Children.Add(configBtn);
        }

        var usageBtn = new AppButton { Content = LocalizationText.Get("plugins.usage.button"), Classes = { "ghost", "compact" } };
        usageBtn.Click += async (_, _) => await OpenPluginUsageAsync(plugin.Manifest);
        actionRow.Children.Add(usageBtn);

        var logsBtn = new AppButton { Content = LocalizationText.Get("日志"), Classes = { "ghost", "compact" } };
        logsBtn.Click += async (_, _) => await OpenPluginLogsAsync(displayName, pluginId);
        actionRow.Children.Add(logsBtn);

        if (plugin.Running)
        {
            var cancel = new AppButton { Content = LocalizationText.Get("取消任务"), Classes = { "secondary", "compact" } };
            cancel.Click += async (_, _) => await RunPluginActionAsync(() => plugins.CancelAsync(pluginId));
            actionRow.Children.Add(cancel);
        }

        if (!plugin.IsBuiltIn)
        {
            var uninstall = new AppButton { Content = LocalizationText.Get("卸载"), Classes = { "ghost", "compact" } };
            uninstall.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is Window owner)
                {
                    var confirm = new ConfirmDialog(
                        LocalizationText.Get("卸载插件"),
                        LocalizationText.Get("确定要卸载「{0}」吗？插件的本地配置数据会保留。", displayName),
                        LocalizationText.Get("卸载"),
                        LocalizationText.Get("取消"),
                        isDanger: true);
                    if (!await confirm.ShowDialog<bool>(owner)) return;
                }
                await RunPluginActionAsync(() => plugins.UninstallAsync(pluginId, clearData: false));
            };
            actionRow.Children.Add(uninstall);
        }
    }

    private AppButton CreateInstallActionButton(PluginMarketItem item, InstalledPlugin? existing, bool primary)
    {
        bool sameVersion = existing != null && string.Equals(existing.Manifest.Version, item.Manifest.Version, StringComparison.Ordinal);
        bool hasUpdate = existing != null && !sameVersion;
        var label = sameVersion ? LocalizationText.Get("已安装")
            : hasUpdate ? LocalizationText.Get("更新") : LocalizationText.Get("安装");

        var btn = new AppButton
        {
            Content = label,
            Classes = { (!sameVersion && (primary || hasUpdate)) ? "primary" : "secondary", "compact" },
            IsEnabled = !sameVersion && (existing == null || !existing.IsBuiltIn)
        };
        btn.Click += async (_, _) => await InstallMarketItemAsync(item);
        return btn;
    }

    private AppButton CreateLikeButton(PluginMarketItem item, bool compactGhost = false)
    {
        var icon = new PathIcon
        {
            Data = Geometry.Parse(item.Liked ? Icons.HeartFilled : Icons.Heart),
            Width = compactGhost ? 12 : 13,
            Height = compactGhost ? 12 : 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        var text = new TextBlock
        {
            Text = PluginMarketClient.FormatCount(item.LikeCount),
            FontSize = compactGhost ? 11 : 12,
            LineHeight = 16,
            VerticalAlignment = VerticalAlignment.Center
        };
        var btn = new AppButton
        {
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { icon, text }
            }
        };
        if (compactGhost)
        {
            btn.Classes.Add("plugin-inline-action");
            btn.Padding = new Thickness(5, 0);
        }
        else
        {
            btn.Classes.Add("secondary");
            btn.Classes.Add("compact");
        }
        ToolTip.SetTip(btn, LocalizationText.Get("点赞好评"));
        if (item.Liked) btn.Classes.Add("plugin-liked");
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await TogglePluginLikeAsync(item); }
            finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    private static StackPanel BuildPublisherBadge(string publisherName, bool isOfficial, string? reviewStatus)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        if (isOfficial)
        {
            row.Children.Add(new PathIcon
            {
                Data = Geometry.Parse(Icons.ShieldCheckmark),
                Width = 12,
                Height = 12,
                Classes = { "plugin-official-icon" },
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = PluginMarketClient.OfficialCommunityName,
                Classes = { "plugin-official-text" },
                FontSize = 11.5,
                LineHeight = 16,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            row.Children.Add(new TextBlock
            {
                Text = publisherName,
                Classes = { "settings-description" },
                FontSize = 11.5,
                LineHeight = 16,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (string.Equals(reviewStatus, "pending", StringComparison.OrdinalIgnoreCase))
            {
                row.Children.Add(new TextBlock
                {
                    Text = "• " + LocalizationText.Get("未审核"),
                    Classes = { "plugin-pending-text" },
                    FontSize = 11,
                    LineHeight = 16,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
        }
        return row;
    }

    private static StackPanel CreateInlineIconMetric(string iconData, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Spacing = 3,
        VerticalAlignment = VerticalAlignment.Center,
        Children =
        {
            new PathIcon { Data = Geometry.Parse(iconData), Classes = { "plugin-meta-icon" } },
            new TextBlock { Text = text, Classes = { "settings-description" }, FontSize = 11, LineHeight = 16, VerticalAlignment = VerticalAlignment.Center }
        }
    };

    internal static Border CreatePluginIconBox(
        string? iconKey,
        double boxSize,
        double glyphSize,
        string? iconUrl = null,
        string? localIconPath = null,
        Func<bool>? isAlive = null)
    {
        var corner = new CornerRadius(boxSize >= 44 ? 12 : 9);
        var border = new Border
        {
            Width = boxSize,
            Height = boxSize,
            CornerRadius = corner,
            ClipToBounds = true,
            Classes = { "plugin-icon-box" },
            Child = new PathIcon
            {
                Data = Geometry.Parse(ResolvePluginIconSvg(iconKey)),
                Width = glyphSize,
                Height = glyphSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        void ApplyBitmap(Bitmap bmp)
        {
            border.Background = Brushes.Transparent;
            border.Child = new Image
            {
                Source = bmp,
                Width = boxSize,
                Height = boxSize,
                Stretch = Stretch.UniformToFill
            };
        }

        if (!string.IsNullOrWhiteSpace(localIconPath))
        {
            var localBmp = TryLoadLocalPluginIcon(localIconPath);
            if (localBmp != null)
            {
                ApplyBitmap(localBmp);
                return border;
            }
        }

        if (!string.IsNullOrWhiteSpace(iconUrl) &&
            Uri.TryCreate(iconUrl.Trim(), UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps)
        {
            var url = uri.AbsoluteUri;
            if (PluginIconBitmapCache.TryGet(url, out var cached))
            {
                if (cached != null) ApplyBitmap(cached);
                return border;
            }

            _ = LoadRemotePluginIconAsync(url, border, boxSize, isAlive);
        }

        return border;
    }

    private static Bitmap? TryLoadLocalPluginIcon(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length >= MaxCustomPluginIconBytes)
                return null;
            var cacheKey = $"file:{path}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
            if (PluginIconBitmapCache.TryGet(cacheKey, out var cached)) return cached;
            var bmp = TryDecodePluginIcon(File.ReadAllBytes(path));
            if (bmp == null) return null;
            PluginIconBitmapCache.Add(cacheKey, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsAcceptablePluginIcon(Bitmap bitmap)
        => (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height <= MaxPluginIconPixels;

    private static Bitmap? TryDecodePluginIcon(byte[] bytes)
    {
        try
        {
            using var encoded = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(encoded);
            if (codec == null || (long)codec.Info.Width * codec.Info.Height > MaxPluginIconPixels)
                return null;
            using var ms = new MemoryStream(bytes);
            var bitmap = new Bitmap(ms);
            if (IsAcceptablePluginIcon(bitmap)) return bitmap;
            bitmap.Dispose();
            return null;
        }
        catch { return null; }
    }

    private static async Task LoadRemotePluginIconAsync(string url, Border target, double boxSize, Func<bool>? isAlive)
    {
        try
        {
            var load = RemotePluginIconLoads.GetOrAdd(
                url,
                key => new Lazy<Task<Bitmap?>>(() => LoadRemotePluginIconBitmapAsync(key), LazyThreadSafetyMode.ExecutionAndPublication));
            Bitmap? bmp;
            try { bmp = await load.Value.ConfigureAwait(false); }
            finally
            {
                if (RemotePluginIconLoads.TryGetValue(url, out var current) && ReferenceEquals(current, load))
                    RemotePluginIconLoads.TryRemove(url, out _);
            }
            if (bmp == null || isAlive?.Invoke() == false) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (isAlive?.Invoke() == false) return;
                target.Background = Brushes.Transparent;
                target.Child = new Image
                {
                    Source = bmp,
                    Width = boxSize,
                    Height = boxSize,
                    Stretch = Stretch.UniformToFill
                };
            });
        }
        catch { }
    }

    private static async Task<Bitmap?> LoadRemotePluginIconBitmapAsync(string url)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var resp = await SharedPluginMarketHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength is >= MaxCustomPluginIconBytes) return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[8192];
            int n;
            while ((n = await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n >= MaxCustomPluginIconBytes) return null;
                ms.Write(buf, 0, n);
            }
            if (ms.Length == 0) return null;
            var bmp = TryDecodePluginIcon(ms.ToArray());
            if (bmp == null) return null;
            PluginIconBitmapCache.Add(url, bmp);
            return bmp;
        }
        catch { return null; }
    }

    private static string ResolvePluginIconSvg(string? icon) => (icon ?? "").Trim().ToLowerInvariant() switch
    {
        "compare" or "split" => Icons.SplitVertical,
        "svn" => Icons.SvnTrunk,
        "image" => Icons.Image,
        "document" => Icons.NewFile,
        "pdf" => Icons.FilePdf,
        "table" => Icons.Table,
        "code" => Icons.Code,
        "video" => Icons.VideoClip,
        "audio" => Icons.Music,
        "compress" => Icons.Compress,
        "options" => Icons.Options,
        "apps" => Icons.Apps,
        _ => Icons.Convert
    };

    private static string FormatDisplayDate(string? weekDate)
    {
        if (DateTime.TryParse(weekDate, out var dt))
            return dt.ToString("M月d日");
        return DateTime.Now.ToString("M月d日");
    }

    private async Task OpenPluginSettingsAsync(string pluginId, PluginFormSchema schema)
    {
        if (_plugins == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var saved = await PluginFormDialog.ShowPluginSettingsAsync(owner, _plugins.Storage, pluginId, schema);
        if (saved && !_pluginsClosed) PluginStatusText.Text = LocalizationText.Get("已保存插件配置。");
    }

    private async Task OpenPluginUsageAsync(PluginManifest manifest)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var dialog = new PluginUsageDialog(manifest, PluginMenuPreferences.ShouldGroupInExtensions(_settingsService));
        await dialog.ShowDialog(owner);
    }

    private async Task OpenPluginLogsAsync(string displayName, string pluginId)
    {
        if (_plugins == null || TopLevel.GetTopLevel(this) is not Window owner) return;
        var lines = _plugins.GetLogs(pluginId);
        var joined = lines.Length == 0 ? LocalizationText.Get("暂无运行日志。") : string.Join("\n", lines);
        var dialog = new PluginResultDialog(new PluginResultViewSchema
        {
            Title = LocalizationText.Get("{0} · 诊断日志", displayName),
            Summary = joined,
            CopyAllText = lines.Length > 0 ? joined : null
        });
        await dialog.ShowDialog(owner);
    }

    private static string FormatPermissions(string[]? permissions)
    {
        if (permissions is not { Length: > 0 }) return LocalizationText.Get("无特殊权限");
        return string.Join("、", permissions.Select(p => p switch
        {
            PluginPermissions.FilesRead => LocalizationText.Get("读取所选文件"),
            PluginPermissions.FilesWriteOutput => LocalizationText.Get("生成新文件"),
            PluginPermissions.FilesModifyInPlace => LocalizationText.Get("原地修改文件"),
            PluginPermissions.Storage => LocalizationText.Get("插件配置存储"),
            PluginPermissions.Secrets => LocalizationText.Get("加密凭证存储"),
            PluginPermissions.Clipboard => LocalizationText.Get("读写剪贴板"),
            PluginPermissions.Network => LocalizationText.Get("访问网络"),
            PluginPermissions.ToolsHash => LocalizationText.Get("哈希计算"),
            PluginPermissions.ToolsZip => LocalizationText.Get("压缩与解压"),
            PluginPermissions.ToolsImage => LocalizationText.Get("图像处理与 EXIF"),
            PluginPermissions.ToolsPdf => LocalizationText.Get("PDF 工具"),
            PluginPermissions.ToolsDocument => LocalizationText.Get("文档转换"),
            PluginPermissions.ToolsMedia => LocalizationText.Get("音视频转换"),
            PluginPermissions.ToolsCanvas => LocalizationText.Get("2D 画布渲染"),
            PluginPermissions.ProcessExec => LocalizationText.Get("调用本机命令行工具"),
            PluginPermissions.WorkspacePick => LocalizationText.Get("选择并访问授权文件夹"),
            PluginPermissions.HostNavigation => LocalizationText.Get("打开目录与终端"),
            _ => p
        }));
    }

    private async Task RunPluginActionAsync(Func<Task> action)
    {
        try { await action(); if (!_pluginsClosed) PluginStatusText.Text = ""; }
        catch (OperationCanceledException) { if (!_pluginsClosed) PluginStatusText.Text = LocalizationText.Get("已取消"); }
        catch (Exception ex) { if (!_pluginsClosed) PluginStatusText.Text = ex.Message; }
        finally { if (!_pluginsClosed) RenderPlugins(); }
    }
}
