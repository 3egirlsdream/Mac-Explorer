using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 pixel &amp; feature parity migration of Views/SettingsView.Plugins.cs and
/// Views/SettingsView.axaml (Plugins tab): Discover marketplace (Featured hero,
/// TopUsed / TopLiked leaderboards, category chips, source/sort dropdowns, 2-column
/// plugin cards, pagination, search/refresh, like/install/detail), Installed &amp; Built-in
/// management cards (usage guide, permissions, config form, logs, cancel, uninstall),
/// and native .mexplug package import.
/// </summary>
public sealed partial class AwSettingsView
{
    private const string PluginMarketClientIdKey = "plugin_market_client_id";

    private enum PluginSubTab { Discover, Installed, BuiltIn }

    private PluginManager? _plugins;
    private PluginMarketClient? _pluginMarket;
    private bool _pluginsInitialized;
    private bool _pluginsClosed;
    private Action<string>? _pluginSettingChangedHandler;

    private PluginSubTab _pluginTab = DistributionChannel.IsAppStore ? PluginSubTab.Installed : PluginSubTab.Discover;
    private bool _groupPluginMenus;
    private string? _pluginStatus;

    private string _marketKeyword = "";
    private string _marketCategory = "all";
    private string _marketSource = "all";
    private string _marketSort = "hot";
    private int _marketPage;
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

    private string GetOrCreateMarketClientId()
    {
        var settings = _services.GetService<ISettingsService>();
        var existing = settings?.Get(PluginMarketClientIdKey, "");
        if (!string.IsNullOrWhiteSpace(existing)) return existing;
        var created = Guid.NewGuid().ToString("N");
        settings?.Set(PluginMarketClientIdKey, created);
        return created;
    }

    private void SyncGroupPluginMenusFromSettings()
    {
        var settings = _services.GetService<ISettingsService>();
        _groupPluginMenus = PluginMenuPreferences.ShouldGroupInExtensions(settings);
    }

    private void ApplyInitialPluginProps(string? subTab, string? marketKeyword, bool triggerLoad)
    {
        if (!string.IsNullOrWhiteSpace(subTab))
        {
            var normalized = subTab.Trim().ToLowerInvariant();
            _pluginTab = normalized switch
            {
                "discover" when !DistributionChannel.IsAppStore => PluginSubTab.Discover,
                "builtin" => PluginSubTab.BuiltIn,
                "installed" => PluginSubTab.Installed,
                _ => _pluginTab
            };
        }

        if (!string.IsNullOrWhiteSpace(marketKeyword) && !DistributionChannel.IsAppStore)
        {
            var normalizedKeyword = NormalizeMarketSearchKeyword(marketKeyword);
            _pluginTab = PluginSubTab.Discover;
            _marketKeyword = normalizedKeyword;
            _marketCategory = "all";
            _marketSource = "all";
            _marketSort = "hot";
            if (triggerLoad && _pluginMarket != null && !_pluginsClosed)
            {
                var task = LoadPluginMarketListAsync(reset: true);
                GC.KeepAlive(task);
            }
        }
    }

    private static string NormalizeMarketSearchKeyword(string keyword)
    {
        var trimmed = (keyword ?? "").Trim();
        var normalized = PreviewExtensionHelper.ToSearchKeyword(trimmed);
        if (string.IsNullOrEmpty(normalized) && !string.IsNullOrEmpty(trimmed))
        {
            var candidate = trimmed.TrimStart('.');
            var ext = Path.GetExtension("f." + candidate);
            if (ext.Length > 1) normalized = ext[1..].ToLowerInvariant();
        }
        return normalized;
    }

    private void InitializePluginsOnMount()
    {
        _pluginsClosed = false;
        SyncGroupPluginMenusFromSettings();

        if (_plugins == null)
            _plugins = _services.GetService<PluginManager>();
        if (_plugins == null) return;

        if (!DistributionChannel.IsAppStore && _pluginMarket == null)
            _pluginMarket = new PluginMarketClient(AwPluginIconHelper.SharedMarketHttp);

        if (!_pluginsInitialized)
        {
            _pluginsInitialized = true;
            _plugins.Changed -= OnPluginRegistryChanged;
            _plugins.Changed += OnPluginRegistryChanged;

            var settings = _services.GetService<ISettingsService>();
            if (settings != null && _pluginSettingChangedHandler == null)
            {
                _pluginSettingChangedHandler = OnPluginMenuSettingChanged;
                settings.SettingChanged += _pluginSettingChangedHandler;
            }

            var initTask = RunPluginActionAsync(() => _plugins.InitializeAsync());
            GC.KeepAlive(initTask);
        }

        if (!DistributionChannel.IsAppStore &&
            _pluginTab == PluginSubTab.Discover &&
            _marketDiscover == null &&
            _marketItems.Count == 0 &&
            !_marketLoading)
        {
            var task = !string.IsNullOrWhiteSpace(_marketKeyword)
                ? LoadPluginMarketListAsync(reset: true)
                : LoadPluginDiscoverAndListAsync();
            GC.KeepAlive(task);
        }
    }

    private void DisposePluginsOnUnmount()
    {
        _pluginsClosed = true;
        CancelMarketRequest(ref _marketCts);
        CancelMarketRequest(ref _discoverCts);

        if (_plugins != null)
            _plugins.Changed -= OnPluginRegistryChanged;
        _pluginsInitialized = false;

        var settings = _services.GetService<ISettingsService>();
        if (settings != null && _pluginSettingChangedHandler != null)
            settings.SettingChanged -= _pluginSettingChangedHandler;
        _pluginSettingChangedHandler = null;
    }

    private void OnPluginMenuSettingChanged(string key)
    {
        if (key != PluginMenuPreferences.GroupInExtensionsKey || _pluginsClosed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_pluginsClosed || !IsMounted) return;
            SyncGroupPluginMenusFromSettings();
            Invalidate();
        });
    }

    private void OnPluginRegistryChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_pluginsClosed && IsMounted) Invalidate();
        });
    }

    internal void OpenPluginMarketSearch(string keyword)
    {
        if (DistributionChannel.IsAppStore) return;
        _section = "plugins";
        _pluginTab = PluginSubTab.Discover;
        _marketKeyword = NormalizeMarketSearchKeyword(keyword);
        _marketCategory = "all";
        _marketSource = "all";
        _marketSort = "hot";
        _plugins ??= _services.GetService<PluginManager>();
        if (_pluginMarket == null)
            _pluginMarket = new PluginMarketClient(AwPluginIconHelper.SharedMarketHttp);
        if (IsMounted) Invalidate();
        var task = LoadPluginMarketListAsync(reset: true);
        GC.KeepAlive(task);
    }

    internal void SelectPluginSubTabForTest(string subTab)
    {
        ApplyInitialPluginProps(subTab, null, triggerLoad: false);
        if (IsMounted) Invalidate();
    }

    internal void SetPluginMarketSnapshotForTest(
        PluginManager plugins,
        PluginMarketDiscoverResponse discover,
        IReadOnlyList<PluginMarketItem> items)
    {
        CancelMarketRequest(ref _marketCts);
        CancelMarketRequest(ref _discoverCts);
        _plugins = plugins;
        _section = "plugins";
        _pluginTab = PluginSubTab.Discover;
        _marketDiscover = discover;
        _marketItems.Clear();
        _marketItems.AddRange(items);
        _marketTotal = items.Count;
        _marketCategories = discover.Categories ?? [];
        _marketError = null;
        _marketLoading = false;
        _discoverLoading = false;
        if (IsMounted) Invalidate();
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
        _section = "plugins";
        _pluginTab = PluginSubTab.Discover;
        _marketItems.Clear();
        _marketItems.AddRange(items);
        _marketHasMore = hasMore;
        _marketTotal = total > 0 ? total : items.Count;
        if (categories != null) _marketCategories = categories;
        _marketError = null;
        _marketLoading = false;
        if (IsMounted) Invalidate();
    }

    internal void SetPluginMarketDiscoverSnapshotForTest(
        PluginManager plugins,
        PluginMarketDiscoverResponse discover)
    {
        CancelMarketRequest(ref _discoverCts);
        _plugins = plugins;
        _section = "plugins";
        _pluginTab = PluginSubTab.Discover;
        _marketDiscover = discover;
        if (_marketCategories.Length == 0 && discover.Categories is { Length: > 0 })
            _marketCategories = discover.Categories;
        _discoverLoading = false;
        if (IsMounted) Invalidate();
    }

    internal void ConfigurePluginMarketForTest(PluginManager plugins, PluginMarketClient market)
    {
        _plugins = plugins;
        _pluginMarket = market;
        _section = "plugins";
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

    internal Node BuildPluginsPageForTest() => BuildPluginsPage();

    // ==================== MARKET NETWORK OPERATIONS ====================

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
        if (IsMounted) Invalidate();

        var clientId = GetOrCreateMarketClientId();
        var listTask = LoadPluginMarketPageAsync(0, reset: true, listCts, clientId);
        var discoverTask = LoadPluginDiscoverAsync(discoverCts, clientId);
        await Task.WhenAll(listTask, discoverTask);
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
        if (IsMounted) Invalidate();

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
                cts.Token).ConfigureAwait(false);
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
            if (!_pluginsClosed) Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        }
    }

    private async Task LoadPluginDiscoverAsync(CancellationTokenSource cts, string clientId)
    {
        try
        {
            var discover = await _pluginMarket!.DiscoverAsync(clientId, cts.Token).ConfigureAwait(false);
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
            if (!_pluginsClosed) Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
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
            var res = await _pluginMarket.ToggleLikeAsync(item.Manifest.Id, clientId, CancellationToken.None).ConfigureAwait(false);
            ApplyLikeUpdate(res);
            if (!_pluginsClosed) Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
            return res;
        }
        catch (Exception ex)
        {
            if (!_pluginsClosed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _pluginStatus = ex.Message;
                    if (IsMounted) Invalidate();
                });
            }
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

    private async Task<bool> ConfirmPluginPermissionsAsync(PluginManifest manifest)
    {
        var perms = AwPluginIconHelper.FormatPermissions(manifest.Permissions);
        var approved = await AwPluginSurfaceDialog.ShowFormModalAsync(new PluginFormSchema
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
                    Id = "_info",
                    Type = "note",
                    Label = LocalizationText.Get("插件信息"),
                    Description = $"{LocalizationText.Get("版本")}：{manifest.Version}    {LocalizationText.Get("架构")}：{manifest.Architecture}\n{LocalizationText.Get("所需权限")}：{perms}"
                }
            ]
        }).ConfigureAwait(false);
        return approved != null;
    }

    private async Task InstallMarketItemAsync(PluginMarketItem item)
    {
        if (_plugins == null || _pluginMarket == null || DistributionChannel.IsAppStore) return;
        var clientId = GetOrCreateMarketClientId();
        await RunPluginActionAsync(async () =>
        {
            if (!await ConfirmPluginPermissionsAsync(item.Manifest).ConfigureAwait(false)) return;
            var progress = new Progress<double?>(pct =>
            {
                if (_pluginsClosed) return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_pluginsClosed) return;
                    _pluginStatus = pct is { } p
                        ? LocalizationText.Get("正在下载 {0}… {1:0}%", item.Manifest.Name, Math.Clamp(p, 0, 100))
                        : LocalizationText.Get("正在下载 {0}…", item.Manifest.Name);
                    if (IsMounted) Invalidate();
                });
            });
            var installed = await _pluginMarket.InstallAsync(item, _plugins, progress, clientId, CancellationToken.None).ConfigureAwait(false);
            if (!_pluginsClosed)
            {
                ToastManager.Show(
                    PluginUsageGuide.FormatInstallToast(
                        installed.Manifest,
                        PluginMenuPreferences.ShouldGroupInExtensions(_services.GetService<ISettingsService>())),
                    "success");
            }
        });
    }

    private void ImportLocalPlugin()
    {
        if (_plugins == null) return;
        var storage = AwHostBridge.StorageProvider;
        if (storage != null && storage.IsSupported)
        {
            var task = ImportLocalPluginViaNativePickerAsync(new AwStorageProviderAdapter(storage));
            GC.KeepAlive(task);
            return;
        }
        PromptImportPluginPathFallback();
    }

    private async Task ImportLocalPluginViaNativePickerAsync(IStorageProvider provider)
    {
        if (_plugins == null) return;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LocalizationText.Get("导入本地插件"),
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("MacExplorer Wasm 插件") { Patterns = ["*.mexplug"] }]
            }).ConfigureAwait(false);
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(path)) return;
            await InstallLocalPluginFileAsync(path).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _pluginStatus = ex.Message;
                if (IsMounted) Invalidate();
            });
        }
    }

    private void PromptImportPluginPathFallback()
    {
        var pathDraft = "";
        AwModalHost.Show(
            LocalizationText.Get("导入本地插件"),
            close =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new Span("请输入本地 .mexplug 插件包的完整路径：")
                {
                    Style = "font-size:12.5px;color:var(--text-secondary);"
                });
                root.Children.Add(new global::AwAUI.UI.Input
                {
                    Placeholder = "/path/to/plugin.mexplug",
                    Style = "width:100%;height:30px;padding:0 10px;border-radius:7px;background:var(--dialog-group-bg);color:var(--text-primary);font-family:var(--font-mono);font-size:12px;border:none;outline:none;",
                    OnInput = e => pathDraft = e.Value ?? ""
                });
                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;" };
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("取消"), close, "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button(LocalizationText.Get("安装"), () =>
                {
                    var pkg = pathDraft.Trim();
                    if (string.IsNullOrEmpty(pkg) || !File.Exists(pkg))
                    {
                        ToastManager.Show("未找到指定插件文件", "warning");
                        return;
                    }
                    close();
                    var task = InstallLocalPluginFileAsync(pkg);
                    GC.KeepAlive(task);
                }, "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 460);
    }

    private async Task InstallLocalPluginFileAsync(string path)
    {
        if (_plugins == null) return;
        await RunPluginActionAsync(async () =>
        {
            var inspected = _plugins.InspectPackage(path);
            if (!await ConfirmPluginPermissionsAsync(inspected.Manifest).ConfigureAwait(false)) return;
            var installed = await _plugins.InstallAsync(path, "local").ConfigureAwait(false);
            if (!_pluginsClosed)
            {
                _pluginTab = PluginSubTab.Installed;
                ToastManager.Show(
                    PluginUsageGuide.FormatInstallToast(
                        installed.Manifest,
                        PluginMenuPreferences.ShouldGroupInExtensions(_services.GetService<ISettingsService>())),
                    "success");
            }
        });
    }

    private void OpenPluginDetail(PluginMarketItem item)
    {
        if (_plugins == null) return;
        var existing = _plugins.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, item.Manifest.Id, StringComparison.Ordinal));
        var clientId = GetOrCreateMarketClientId();
        var grouped = PluginMenuPreferences.ShouldGroupInExtensions(_services.GetService<ISettingsService>());
        AwPluginDetailDialog.Show(
            item,
            existing,
            DistributionChannel.IsAppStore ? null : InstallMarketItemAsync,
            DistributionChannel.IsAppStore ? null : TogglePluginLikeAsync,
            _pluginMarket == null ? null : (id, ct) => _pluginMarket.GetDetailsAsync(id, clientId, ct),
            grouped);
    }

    private void OpenPluginSettings(string pluginId, PluginFormSchema schema)
    {
        if (_plugins == null) return;
        var task = Task.Run(async () =>
        {
            var saved = await AwPluginSurfaceDialog.ShowPluginSettingsAsync(_plugins.Storage, pluginId, schema).ConfigureAwait(false);
            if (saved && !_pluginsClosed)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    _pluginStatus = LocalizationText.Get("已保存插件配置。");
                    ToastManager.Show(_pluginStatus, "success");
                    if (IsMounted) Invalidate();
                });
            }
        });
        GC.KeepAlive(task);
    }

    private void OpenPluginUsage(PluginManifest manifest)
    {
        var grouped = PluginMenuPreferences.ShouldGroupInExtensions(_services.GetService<ISettingsService>());
        AwPluginUsageDialog.Show(manifest, grouped);
    }

    private void OpenPluginLogs(string displayName, string pluginId)
    {
        if (_plugins == null) return;
        var lines = _plugins.GetLogs(pluginId);
        var joined = lines.Length == 0 ? LocalizationText.Get("暂无运行日志。") : string.Join("\n", lines);
        AwPluginSurfaceDialog.ShowResultModal(new PluginResultViewSchema
        {
            Title = LocalizationText.Get("{0} · 诊断日志", displayName),
            Summary = joined,
            CopyAllText = lines.Length > 0 ? joined : null
        });
    }

    private async Task RunPluginActionAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
            if (!_pluginsClosed)
                Dispatcher.UIThread.Post(() => { _pluginStatus = ""; if (IsMounted) Invalidate(); });
        }
        catch (OperationCanceledException)
        {
            if (!_pluginsClosed)
                Dispatcher.UIThread.Post(() => { _pluginStatus = LocalizationText.Get("已取消"); if (IsMounted) Invalidate(); });
        }
        catch (Exception ex)
        {
            if (!_pluginsClosed)
                Dispatcher.UIThread.Post(() => { _pluginStatus = ex.Message; if (IsMounted) Invalidate(); });
        }
        finally
        {
            if (!_pluginsClosed)
                Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        }
    }

    // ==================== BUILD PLUGINS PAGE ====================

    private Div BuildPluginsPage()
    {
        var settings = _services.GetService<ISettingsService>();
        _plugins ??= _services.GetService<PluginManager>();
        var col = new Div { Style = "display:flex;flex-direction:column;gap:16px;" };

        // 1. Page Header: Title + Description + Open Platform + Import (.mexplug)
        var headerActions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
        };
        headerActions.Children.Add(GlobalControls.Button(
            LocalizationText.Get("plugins.open_platform"),
            () => AwPluginIconHelper.OpenExternalUrl(PluginMarketClient.OpenPlatformUrl),
            "ghost",
            compact: true));
        headerActions.Children.Add(GlobalControls.Button(
            LocalizationText.Get("plugins.import_local"),
            ImportLocalPlugin,
            "secondary",
            compact: true));
        col.Children.Add(BuildPageHeader(
            LocalizationText.Get("ui.183"),
            LocalizationText.Get("settings.plugins.description"),
            headerActions));

        // 2. Group plugin context menus card
        col.Children.Add(BuildGroup(
            BuildRow(
                LocalizationText.Get("plugins.menu.group_title"),
                GlobalControls.CompactToggleSwitch(_groupPluginMenus, on =>
                {
                    if (_groupPluginMenus == on) return;
                    _groupPluginMenus = on;
                    settings?.Set(PluginMenuPreferences.GroupInExtensionsKey, on);
                    Invalidate();
                }),
                LocalizationText.Get("plugins.menu.group_desc"))));

        // 3. Inline status (hidden when empty)
        if (!string.IsNullOrWhiteSpace(_pluginStatus))
            col.Children.Add(BuildInlineStatus(_pluginStatus));

        if (_plugins == null) return col;

        var rowsWrap = new Div { Style = "display:flex;flex-direction:column;gap:14px;" };
        var externalCount = _plugins.Plugins.Count(p => !p.IsBuiltIn);
        var builtInCount = _plugins.Plugins.Count(p => p.IsBuiltIn);

        // 4. Sub-tab toolbar (Discover / Installed / Built-in + Search & Refresh on Discover)
        rowsWrap.Children.Add(BuildPluginToolbar(externalCount, builtInCount));

        // 5. Active tab body
        if (_pluginTab == PluginSubTab.Discover && !DistributionChannel.IsAppStore)
            rowsWrap.Children.Add(BuildDiscoverContent());
        else
            rowsWrap.Children.Add(BuildPluginCollectionContent(_pluginTab == PluginSubTab.BuiltIn));

        col.Children.Add(rowsWrap);
        return col;
    }

    private Div BuildPluginToolbar(int externalCount, int builtInCount)
    {
        var bar = new Div
        {
            Style = "display:grid;grid-template-columns:auto minmax(0,1fr) auto;column-gap:12px;align-items:center;"
        };

        var seg = new Div { Class = "segmented-control" };
        if (!DistributionChannel.IsAppStore)
            seg.Children.Add(BuildSubTabButton(LocalizationText.Get("plugins.tab.discover"), PluginSubTab.Discover));

        var installedLabel = externalCount > 0
            ? $"{LocalizationText.Get("plugins.tab.installed")} ({externalCount})"
            : LocalizationText.Get("plugins.tab.installed");
        seg.Children.Add(BuildSubTabButton(installedLabel, PluginSubTab.Installed));

        var builtInLabel = builtInCount > 0
            ? $"{LocalizationText.Get("plugins.tab.builtin")} ({builtInCount})"
            : LocalizationText.Get("plugins.tab.builtin");
        seg.Children.Add(BuildSubTabButton(builtInLabel, PluginSubTab.BuiltIn));
        bar.Children.Add(seg);

        // Middle spacer column
        bar.Children.Add(new Div());

        if (_pluginTab == PluginSubTab.Discover && !DistributionChannel.IsAppStore)
        {
            var rightTools = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
            };
            var searchInput = new global::AwAUI.UI.Input
            {
                Class = "plugin-search-input",
                Placeholder = LocalizationText.Get("搜索在线插件…"),
                Value = _marketKeyword,
                OnInput = e => _marketKeyword = e.Value ?? "",
                OnSubmit = e =>
                {
                    _marketKeyword = (e.Value ?? _marketKeyword).Trim();
                    var task = LoadPluginMarketListAsync(reset: true);
                    GC.KeepAlive(task);
                }
            };
            rightTools.Children.Add(searchInput);

            rightTools.Children.Add(GlobalControls.Button(
                LocalizationText.Get("搜索"),
                () =>
                {
                    _marketKeyword = _marketKeyword.Trim();
                    var task = LoadPluginMarketListAsync(reset: true);
                    GC.KeepAlive(task);
                },
                "secondary",
                compact: true,
                enabled: !_marketLoading));

            rightTools.Children.Add(GlobalControls.Button(
                null,
                () =>
                {
                    var task = LoadPluginDiscoverAndListAsync();
                    GC.KeepAlive(task);
                },
                "ghost",
                compact: true,
                iconPath: AppIcons.Refresh,
                iconSize: 14,
                title: LocalizationText.Get("刷新"),
                isIconOnly: true,
                enabled: !_marketLoading && !_discoverLoading));

            bar.Children.Add(rightTools);
        }
        else
        {
            bar.Children.Add(new Div());
        }

        return bar;
    }

    private Div BuildSubTabButton(string label, PluginSubTab target)
    {
        var active = _pluginTab == target;
        var btn = new Div
        {
            Class = active ? "segment-btn active" : "segment-btn",
            OnClick = _ =>
            {
                if (_pluginTab == target) return;
                _pluginTab = target;
                if (target == PluginSubTab.Discover && _marketDiscover == null && _marketItems.Count == 0 && !_marketLoading)
                {
                    var task = LoadPluginDiscoverAndListAsync();
                    GC.KeepAlive(task);
                }
                else
                {
                    Invalidate();
                }
            },
            Children = { new Span(label) }
        };
        return btn;
    }

    // ==================== DISCOVER TAB ====================

    private Div BuildDiscoverContent()
    {
        var shell = new Div { Style = "display:flex;flex-direction:column;gap:14px;" };
        var installedMap = _plugins?.Plugins.ToDictionary(p => p.Manifest.Id, StringComparer.Ordinal) ?? [];
        bool showingOverview = string.IsNullOrWhiteSpace(_marketKeyword) && _marketCategory == "all" && _marketSource == "all";

        // 1. Hero Overview (Weekly picks + Featured + 2 Leaderboards)
        if (showingOverview && _marketDiscover != null)
        {
            shell.Children.Add(BuildMarketHero(_marketDiscover, installedMap));
        }

        // 2. Category Chips + Source/Sort Dropdowns
        if (_marketItems.Count > 0 || _marketDiscover != null || _marketCategories.Length > 0)
        {
            shell.Children.Add(BuildFilterAndSortBar());
        }

        // 3. List (Error / Loading / Empty / 2-column grid + Load More)
        shell.Children.Add(BuildMarketListSection(installedMap));

        // 4. Quick Import Footer
        bool showFooter = _marketItems.Count > 0
            || _marketDiscover != null
            || !string.IsNullOrWhiteSpace(_marketError)
            || (!_marketLoading && !_discoverLoading);
        if (showFooter)
            shell.Children.Add(BuildQuickImportFooter());

        return shell;
    }

    private Div BuildMarketHero(PluginMarketDiscoverResponse discover, Dictionary<string, InstalledPlugin> installedMap)
    {
        var hero = new Div { Style = "display:flex;flex-direction:column;gap:14px;" };

        var weekHeader = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:baseline;gap:8px;margin:2px 0 -4px 2px;"
        };
        weekHeader.Children.Add(new Span(LocalizationText.Get("本周精选"))
        {
            Style = "font-size:15px;line-height:22px;font-weight:600;color:var(--text-primary);"
        });
        weekHeader.Children.Add(new Span(FormatDisplayDate(discover.WeekDate))
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
        });
        hero.Children.Add(weekHeader);

        if (discover.Featured is { } featured)
            hero.Children.Add(BuildFeaturedHeroCard(featured, installedMap));

        var topUsed = discover.TopUsed ?? [];
        var topLiked = discover.TopLiked ?? [];
        if (topUsed.Length > 0 || topLiked.Length > 0)
        {
            var boards = new Div
            {
                Style = "display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px;align-items:stretch;"
            };
            boards.Children.Add(BuildLeaderboardCard(
                LocalizationText.Get("用的人最多"),
                LocalizationText.Get("MacExplorer 热门"),
                topUsed,
                installedMap,
                showLikes: false));
            boards.Children.Add(BuildLeaderboardCard(
                LocalizationText.Get("最受好评"),
                LocalizationText.Get("社区用户点赞"),
                topLiked,
                installedMap,
                showLikes: true));
            hero.Children.Add(boards);
        }

        return hero;
    }

    private Div BuildFeaturedHeroCard(PluginMarketItem item, Dictionary<string, InstalledPlugin> installedMap)
    {
        var m = item.Manifest;
        installedMap.TryGetValue(m.Id, out var existing);

        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:16px 18px;display:flex;flex-direction:column;gap:12px;"
        };

        card.Children.Add(new Div
        {
            Class = "plugin-hero-badge",
            Children = { new Span(LocalizationText.Get("今日推荐")) }
        });

        var header = new Div
        {
            Style = "display:grid;grid-template-columns:auto minmax(0,1fr);column-gap:14px;align-items:center;"
        };
        header.Children.Add(AwPluginIconHelper.CreateIconBox(
            m.Icon,
            boxSize: 48,
            glyphSize: 22,
            iconUrl: item.IconUrl,
            onRemoteLoaded: () => { if (IsMounted) Invalidate(); },
            isAlive: () => !_pluginsClosed && IsMounted));

        var titleCol = new Div { Style = "display:flex;flex-direction:column;gap:4px;min-width:0;" };
        titleCol.Children.Add(new Span(m.Name)
        {
            Style = "font-size:18px;line-height:24px;font-weight:600;color:var(--text-primary);word-break:break-word;"
        });
        titleCol.Children.Add(AwPluginIconHelper.BuildPublisherBadge(item.EffectivePublisher, item.IsOfficial, item.ReviewStatus));
        header.Children.Add(titleCol);
        card.Children.Add(header);

        if (!string.IsNullOrWhiteSpace(item.EffectiveSummary))
        {
            card.Children.Add(new Span(item.EffectiveSummary)
            {
                Style = "font-size:12px;line-height:18px;color:var(--text-muted);max-height:54px;overflow:hidden;"
            });
        }

        // 3-column metrics grid (matching shared 2-row Grid)
        var metrics = new Div
        {
            Style = "display:grid;grid-template-columns:auto auto auto;column-gap:28px;row-gap:2px;align-self:flex-start;"
        };
        AddHeroMetric(metrics, PluginMarketClient.FormatCount(item.InstallCount), LocalizationText.Get("在用"));
        AddHeroMetric(metrics, PluginMarketClient.CategoryLabel(item.EffectiveCategory), LocalizationText.Get("类型"));
        AddHeroMetric(metrics, $"v{m.Version}", LocalizationText.Get("版本"));
        card.Children.Add(metrics);

        // Action row: Install + Detail + Like
        var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
        actions.Children.Add(CreateInstallActionButton(item, existing, primary: true));
        actions.Children.Add(GlobalControls.Button(
            LocalizationText.Get("详情"),
            () => OpenPluginDetail(item),
            "secondary",
            compact: true));
        actions.Children.Add(CreateLikeButton(item, compactGhost: false));
        card.Children.Add(actions);

        return card;
    }

    private static void AddHeroMetric(Div grid, string value, string label)
    {
        var cell = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
        cell.Children.Add(new Span(value)
        {
            Style = "font-size:15px;line-height:22px;font-weight:600;color:var(--text-primary);white-space:nowrap;"
        });
        cell.Children.Add(new Span(label)
        {
            Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;"
        });
        grid.Children.Add(cell);
    }

    private Div BuildLeaderboardCard(
        string title,
        string subtitle,
        PluginMarketItem[] items,
        Dictionary<string, InstalledPlugin> installedMap,
        bool showLikes)
    {
        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:14px 16px;display:flex;flex-direction:column;gap:8px;min-width:0;"
        };

        var head = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;gap:6px;margin-bottom:4px;" };
        head.Children.Add(new Span(title)
        {
            Style = "font-size:14px;line-height:20px;font-weight:600;color:var(--text-primary);"
        });
        head.Children.Add(new Span(subtitle)
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
        });
        card.Children.Add(head);

        if (items.Length == 0)
        {
            card.Children.Add(new Span(LocalizationText.Get("暂无榜单数据"))
            {
                Style = "font-size:12px;color:var(--text-muted);"
            });
            return card;
        }

        var dark = ThemeStylesheet.IsDark;
        for (int i = 0; i < items.Length; i++)
        {
            var item = items[i];
            installedMap.TryGetValue(item.Manifest.Id, out var existing);
            var row = new Div
            {
                Style = "display:grid;grid-template-columns:20px auto minmax(0,1fr) auto;column-gap:10px;align-items:center;"
            };

            row.Children.Add(new Span((i + 1).ToString())
            {
                Style = "font-size:12px;line-height:16px;font-weight:600;color:var(--text-muted);text-align:center;"
            });
            row.Children.Add(AwPluginIconHelper.CreateIconBox(
                item.Manifest.Icon,
                boxSize: 32,
                glyphSize: 16,
                iconUrl: item.IconUrl,
                onRemoteLoaded: () => { if (IsMounted) Invalidate(); },
                isAlive: () => !_pluginsClosed && IsMounted));

            var info = new Div { Style = "display:flex;flex-direction:column;gap:2px;min-width:0;" };
            info.Children.Add(new Div
            {
                Class = "plugin-title-link",
                OnClick = _ => OpenPluginDetail(item),
                Children =
                {
                    new Span(item.Manifest.Name)
                    {
                        Style = "font-size:13px;line-height:18px;font-weight:500;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                    }
                }
            });

            if (showLikes)
            {
                var subRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;min-width:0;" };
                subRow.Children.Add(FluentIcon.Create(AppIcons.HeartFilled, 10, dark ? "#A4AAB5" : "#59606B"));
                subRow.Children.Add(new Span($"{PluginMarketClient.FormatCount(item.LikeCount)} · {PluginMarketClient.CategoryLabel(item.EffectiveCategory)}")
                {
                    Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
                info.Children.Add(subRow);
            }
            else
            {
                info.Children.Add(new Span($"{PluginMarketClient.CategoryLabel(item.EffectiveCategory)} · {PluginMarketClient.FormatCount(item.InstallCount)} {LocalizationText.Get("人在用")}")
                {
                    Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
            }
            row.Children.Add(info);
            row.Children.Add(CreateInstallActionButton(item, existing, primary: false));
            card.Children.Add(row);
        }

        return card;
    }

    private Div BuildFilterAndSortBar()
    {
        var row = new Div
        {
            Style = "display:grid;grid-template-columns:minmax(0,1fr) auto;column-gap:12px;align-items:center;"
        };

        var pills = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;gap:4px;align-items:center;min-width:0;"
        };
        var categoryEntries = _marketCategories.Length > 0
            ? _marketCategories
            :
            [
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
            var active = string.Equals(_marketCategory, key, StringComparison.OrdinalIgnoreCase);
            pills.Children.Add(new Div
            {
                Class = active ? "plugin-category-chip active" : "plugin-category-chip",
                OnClick = _ =>
                {
                    if (_marketCategory == key) return;
                    _marketCategory = key;
                    var task = LoadPluginMarketListAsync(reset: true);
                    GC.KeepAlive(task);
                },
                Children = { new Span(label) }
            });
        }
        row.Children.Add(pills);

        var selects = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;" };
        selects.Children.Add(BuildDropdown(
            "plugins-market-source",
            [
                ("all", LocalizationText.Get("来源：全部")),
                ("official", LocalizationText.Get("官方社区")),
                ("community", LocalizationText.Get("第三方"))
            ],
            _marketSource,
            s =>
            {
                if (s == _marketSource) return;
                _marketSource = s;
                var task = LoadPluginMarketListAsync(reset: true);
                GC.KeepAlive(task);
            },
            width: 116));

        selects.Children.Add(BuildDropdown(
            "plugins-market-sort",
            [
                ("hot", LocalizationText.Get("排序：最热")),
                ("likes", LocalizationText.Get("最受好评")),
                ("latest", LocalizationText.Get("最新发布"))
            ],
            _marketSort,
            s =>
            {
                if (s == _marketSort) return;
                _marketSort = s;
                var task = LoadPluginMarketListAsync(reset: true);
                GC.KeepAlive(task);
            },
            width: 116));

        row.Children.Add(selects);
        return row;
    }

    private Div BuildMarketListSection(Dictionary<string, InstalledPlugin> installedMap)
    {
        var list = new Div { Style = "display:flex;flex-direction:column;gap:14px;" };

        if (!string.IsNullOrWhiteSpace(_marketError) && _marketItems.Count > 0)
            list.Children.Add(BuildPluginMarketErrorGroup(_marketError));

        if (_marketItems.Count == 0)
        {
            if (_marketLoading)
            {
                list.Children.Add(new Span(LocalizationText.Get("正在加载 MacExplorer 插件市场…"))
                {
                    Style = "font-size:12px;color:var(--text-muted);padding:10px 4px;"
                });
                return list;
            }

            if (!string.IsNullOrWhiteSpace(_marketError))
            {
                list.Children.Add(BuildPluginMarketErrorGroup(_marketError));
                return list;
            }

            list.Children.Add(new Div
            {
                Class = "settings-group",
                Style = "padding:14px 16px;",
                Children =
                {
                    new Span(LocalizationText.Get("暂无匹配的在线插件，可调整筛选条件或导入本地 .mexplug 插件包。"))
                    {
                        Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
                    }
                }
            });
            return list;
        }

        var sectionTitle = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;gap:6px;margin:0 0 -4px 2px;" };
        sectionTitle.Children.Add(new Span(PluginMarketClient.CategoryLabel(_marketCategory))
        {
            Style = "font-size:14px;line-height:20px;font-weight:600;color:var(--text-primary);"
        });
        sectionTitle.Children.Add(new Span(_marketTotal.ToString())
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
        });
        list.Children.Add(sectionTitle);

        // Strict 2-column grid matching Avalonia BuildMarketPluginCard grid
        var cardsGrid = new Div
        {
            Style = "display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:12px;align-items:stretch;"
        };
        foreach (var item in _marketItems)
            cardsGrid.Children.Add(BuildMarketPluginCard(item, installedMap));
        list.Children.Add(cardsGrid);

        if (_marketHasMore)
        {
            list.Children.Add(new Div
            {
                Style = "display:flex;justify-content:center;",
                Children =
                {
                    GlobalControls.Button(
                        _marketLoading ? LocalizationText.Get("正在加载…") : LocalizationText.Get("加载更多"),
                        () =>
                        {
                            var task = LoadPluginMarketListAsync(reset: false);
                            GC.KeepAlive(task);
                        },
                        "secondary",
                        compact: true,
                        enabled: !_marketLoading)
                }
            });
        }

        return list;
    }

    private Div BuildPluginMarketErrorGroup(string error)
    {
        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:14px 16px;display:flex;flex-direction:column;gap:8px;"
        };
        card.Children.Add(new Span(LocalizationText.Get("无法加载插件市场：{0}", error))
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);white-space:pre-wrap;"
        });
        var btnRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
        btnRow.Children.Add(GlobalControls.Button(
            LocalizationText.Get("重试"),
            () =>
            {
                var task = LoadPluginDiscoverAndListAsync();
                GC.KeepAlive(task);
            },
            "secondary",
            compact: true));
        btnRow.Children.Add(GlobalControls.Button(
            LocalizationText.Get("访问 MacExplorer开放平台 ↗"),
            () => AwPluginIconHelper.OpenExternalUrl(PluginMarketClient.OpenPlatformUrl),
            "ghost",
            compact: true));
        card.Children.Add(btnRow);
        return card;
    }

    private Div BuildMarketPluginCard(PluginMarketItem item, Dictionary<string, InstalledPlugin> installedMap)
    {
        var m = item.Manifest;
        installedMap.TryGetValue(m.Id, out var existing);

        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:12px 14px;display:flex;flex-direction:column;gap:10px;min-width:0;"
        };

        // Top row: Icon + Title/Author + Install button
        var top = new Div
        {
            Style = "display:grid;grid-template-columns:auto minmax(0,1fr) auto;column-gap:10px;align-items:center;"
        };
        top.Children.Add(AwPluginIconHelper.CreateIconBox(
            m.Icon,
            boxSize: 38,
            glyphSize: 18,
            iconUrl: item.IconUrl,
            onRemoteLoaded: () => { if (IsMounted) Invalidate(); },
            isAlive: () => !_pluginsClosed && IsMounted));

        var titleCol = new Div { Style = "display:flex;flex-direction:column;gap:2px;min-width:0;" };
        titleCol.Children.Add(new Div
        {
            Class = "plugin-title-link",
            OnClick = _ => OpenPluginDetail(item),
            Children =
            {
                new Span(m.Name)
                {
                    Style = "font-size:14px;line-height:20px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                }
            }
        });
        titleCol.Children.Add(AwPluginIconHelper.BuildPublisherBadge(item.EffectivePublisher, item.IsOfficial, item.ReviewStatus));
        top.Children.Add(titleCol);
        top.Children.Add(CreateInstallActionButton(item, existing, primary: false));
        card.Children.Add(top);

        // Middle 2-line description (exact 36px height keeps paired cards flush)
        var summary = string.IsNullOrWhiteSpace(item.EffectiveSummary)
            ? LocalizationText.Get("暂无插件说明")
            : item.EffectiveSummary;
        card.Children.Add(new Span(summary)
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);min-height:36px;max-height:36px;overflow:hidden;"
        });

        // Footer meta row: Category · Active · Heart Like · Version + Details trigger
        var footer = new Div
        {
            Style = "display:grid;grid-template-columns:minmax(0,1fr) auto;column-gap:8px;align-items:center;"
        };
        var metaRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;overflow:hidden;"
        };
        metaRow.Children.Add(new Span(PluginMarketClient.CategoryLabel(item.EffectiveCategory))
        {
            Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;"
        });
        metaRow.Children.Add(CreateInlineIconMetric(AppIcons.People, PluginMarketClient.FormatCount(item.InstallCount)));
        metaRow.Children.Add(CreateLikeButton(item, compactGhost: true));
        metaRow.Children.Add(new Span($"v{m.Version}")
        {
            Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;"
        });
        footer.Children.Add(metaRow);

        footer.Children.Add(new Div
        {
            Class = "plugin-inline-action",
            OnClick = _ => OpenPluginDetail(item),
            Children = { new Span(LocalizationText.Get("详情")) { Style = "font-size:11px;line-height:16px;" } }
        });
        card.Children.Add(footer);

        return card;
    }

    private Div BuildQuickImportFooter()
    {
        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:12px 16px;display:grid;grid-template-columns:minmax(0,1fr) auto;column-gap:12px;align-items:center;"
        };

        var left = new Div { Style = "display:flex;flex-direction:column;gap:3px;min-width:0;" };
        left.Children.Add(new Span(LocalizationText.Get("已有想装的插件包，或想自己开发插件？"))
        {
            Style = "font-size:13px;font-weight:500;color:var(--text-primary);"
        });
        left.Children.Add(new Span(LocalizationText.Get("支持直接导入本地 .mexplug 包，或前往 MacExplorer开放平台 下载插件、查阅文档与 SDK。"))
        {
            Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
        });
        card.Children.Add(left);

        var right = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;" };
        right.Children.Add(GlobalControls.Button(
            LocalizationText.Get("开发文档 ↗"),
            () => AwPluginIconHelper.OpenExternalUrl(PluginMarketClient.OpenPlatformDocsUrl),
            "ghost",
            compact: true));
        right.Children.Add(GlobalControls.Button(
            LocalizationText.Get("下载 SDK ↗"),
            () => AwPluginIconHelper.OpenExternalUrl(PluginMarketClient.OpenPlatformSdkUrl),
            "ghost",
            compact: true));
        right.Children.Add(GlobalControls.Button(
            LocalizationText.Get("导入本地包"),
            ImportLocalPlugin,
            "primary",
            compact: true));
        card.Children.Add(right);

        return card;
    }

    // ==================== INSTALLED & BUILT-IN TABS ====================

    private Div BuildPluginCollectionContent(bool builtInOnly)
    {
        var shell = new Div { Style = "display:flex;flex-direction:column;gap:14px;" };
        var list = _plugins?.Plugins.Where(p => p.IsBuiltIn == builtInOnly).ToList() ?? [];

        if (list.Count == 0)
        {
            shell.Children.Add(BuildPluginCollectionEmptyState(builtInOnly));
        }
        else
        {
            foreach (var plugin in list)
                shell.Children.Add(BuildInstalledPluginCard(plugin));
        }

        shell.Children.Add(BuildQuickImportFooter());
        return shell;
    }

    private Div BuildPluginCollectionEmptyState(bool builtInOnly)
    {
        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:14px 16px;display:flex;flex-direction:column;gap:8px;align-items:flex-start;"
        };
        card.Children.Add(new Span(builtInOnly
            ? LocalizationText.Get("当前没有内置插件。")
            : LocalizationText.Get("尚未安装任何外部插件。你可以去「发现」浏览插件市场，或点击右上角导入本地 .mexplug 文件。"))
        {
            Style = "font-size:12px;line-height:18px;color:var(--text-muted);"
        });
        if (!builtInOnly && !DistributionChannel.IsAppStore)
        {
            card.Children.Add(GlobalControls.Button(
                LocalizationText.Get("前往发现页"),
                () =>
                {
                    _pluginTab = PluginSubTab.Discover;
                    if (_marketDiscover == null && _marketItems.Count == 0 && !_marketLoading)
                    {
                        var task = LoadPluginDiscoverAndListAsync();
                        GC.KeepAlive(task);
                    }
                    else
                    {
                        Invalidate();
                    }
                },
                "secondary",
                compact: true));
        }
        return card;
    }

    private Div BuildInstalledPluginCard(InstalledPlugin plugin)
    {
        var plugins = _plugins!;
        var pluginId = plugin.Manifest.Id;
        var displayName = pluginId == PluginManager.BuiltInId
            ? LocalizationText.Get("ui.367")
            : plugin.Manifest.Name;
        var sourceLabel = plugin.IsBuiltIn
            ? LocalizationText.Get("内置")
            : plugin.Source == "market" ? LocalizationText.Get("插件市场") : LocalizationText.Get("本地导入");

        var card = new Div
        {
            Class = "settings-group",
            Style = "padding:12px 16px;display:flex;flex-direction:column;gap:4px;"
        };

        var header = new Div
        {
            Style = "display:grid;grid-template-columns:auto minmax(0,1fr) auto;column-gap:12px;align-items:start;"
        };
        header.Children.Add(AwPluginIconHelper.CreateIconBox(
            plugin.Manifest.Icon,
            boxSize: 40,
            glyphSize: 18,
            iconUrl: null,
            localIconPath: plugin.IconPath));

        var details = new Div { Style = "display:flex;flex-direction:column;gap:3px;min-width:0;" };
        var nameLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;" };
        nameLine.Children.Add(new Span(displayName)
        {
            Style = "font-size:13px;line-height:20px;font-weight:600;color:var(--text-primary);"
        });
        var isOfficial = plugin.IsBuiltIn || string.Equals(plugin.Manifest.Developer, PluginMarketClient.OfficialCommunityName, StringComparison.Ordinal);
        var publisher = isOfficial
            ? PluginMarketClient.OfficialCommunityName
            : (string.IsNullOrWhiteSpace(plugin.Manifest.Developer) ? sourceLabel : plugin.Manifest.Developer);
        nameLine.Children.Add(AwPluginIconHelper.BuildPublisherBadge(publisher, isOfficial, isOfficial ? "official" : "approved"));
        details.Children.Add(nameLine);

        details.Children.Add(new Span($"v{plugin.Manifest.Version} · {sourceLabel} · {plugin.Status}")
        {
            Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
        });
        if (!string.IsNullOrWhiteSpace(plugin.Manifest.Description) && pluginId != PluginManager.BuiltInId)
        {
            details.Children.Add(new Span(plugin.Manifest.Description)
            {
                Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
            });
        }

        var usage = PluginUsageGuide.Build(
            plugin.Manifest,
            PluginMenuPreferences.ShouldGroupInExtensions(_services.GetService<ISettingsService>()));
        var usageSpan = new Span(LocalizationText.Get("plugins.usage.card_prefix", usage.ShortSummary))
        {
            Style = "font-size:12px;line-height:17px;color:var(--text-muted);max-height:34px;overflow:hidden;"
        };
        usageSpan.Attributes["title"] = usage.ShortSummary;
        details.Children.Add(usageSpan);

        if (plugin.Manifest.Permissions is { Length: > 0 } perms && !plugin.IsBuiltIn)
        {
            details.Children.Add(new Span(LocalizationText.Get("权限：") + AwPluginIconHelper.FormatPermissions(perms))
            {
                Style = "font-size:12px;line-height:17px;color:var(--text-muted);"
            });
        }
        if (plugin.LastError is { } error)
        {
            details.Children.Add(new Span(LocalizationText.Get("最近错误：") + error)
            {
                Style = "font-size:12px;line-height:17px;color:var(--danger);white-space:pre-wrap;"
            });
        }
        header.Children.Add(details);

        header.Children.Add(GlobalControls.CompactToggleSwitch(plugin.Enabled, on =>
        {
            var task = RunPluginActionAsync(() => plugins.SetEnabledAsync(pluginId, on));
            GC.KeepAlive(task);
        }));
        card.Children.Add(header);

        // Action row (indented 52px matching Avalonia card layout)
        var actionRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;margin-left:52px;margin-top:6px;flex-wrap:wrap;"
        };
        if (plugin.Manifest.SettingsSchema is { } settingsSchema)
        {
            actionRow.Children.Add(GlobalControls.Button(
                LocalizationText.Get("配置"),
                () => OpenPluginSettings(pluginId, settingsSchema),
                "secondary",
                compact: true));
        }
        actionRow.Children.Add(GlobalControls.Button(
            LocalizationText.Get("plugins.usage.button"),
            () => OpenPluginUsage(plugin.Manifest),
            "ghost",
            compact: true));
        actionRow.Children.Add(GlobalControls.Button(
            LocalizationText.Get("日志"),
            () => OpenPluginLogs(displayName, pluginId),
            "ghost",
            compact: true));

        if (plugin.Running)
        {
            actionRow.Children.Add(GlobalControls.Button(
                LocalizationText.Get("取消任务"),
                () =>
                {
                    var task = RunPluginActionAsync(() => plugins.CancelAsync(pluginId));
                    GC.KeepAlive(task);
                },
                "secondary",
                compact: true));
        }

        if (!plugin.IsBuiltIn)
        {
            actionRow.Children.Add(GlobalControls.Button(
                LocalizationText.Get("卸载"),
                () =>
                {
                    var task = ConfirmAndUninstallPluginAsync(plugins, pluginId, displayName);
                    GC.KeepAlive(task);
                },
                "ghost",
                compact: true));
        }

        card.Children.Add(actionRow);
        return card;
    }

    private async Task ConfirmAndUninstallPluginAsync(PluginManager plugins, string pluginId, string displayName)
    {
        var confirmed = await AwCoreDialogs.ConfirmAsync(
            LocalizationText.Get("卸载插件"),
            LocalizationText.Get("确定要卸载「{0}」吗？插件的本地配置数据会保留。", displayName),
            LocalizationText.Get("卸载"),
            LocalizationText.Get("取消"),
            isDanger: true).ConfigureAwait(false);
        if (!confirmed) return;
        await RunPluginActionAsync(() => plugins.UninstallAsync(pluginId, clearData: false)).ConfigureAwait(false);
    }

    // ==================== SMALL SHARED MARKETPLACE CONTROLS ====================

    private Div CreateInstallActionButton(PluginMarketItem item, InstalledPlugin? existing, bool primary)
    {
        bool sameVersion = existing != null && string.Equals(existing.Manifest.Version, item.Manifest.Version, StringComparison.Ordinal);
        bool hasUpdate = existing != null && !sameVersion;
        var label = sameVersion ? LocalizationText.Get("已安装")
            : hasUpdate ? LocalizationText.Get("更新") : LocalizationText.Get("安装");
        var variant = (!sameVersion && (primary || hasUpdate)) ? "primary" : "secondary";
        var enabled = !sameVersion && (existing == null || !existing.IsBuiltIn);

        return GlobalControls.Button(
            label,
            () =>
            {
                var task = InstallMarketItemAsync(item);
                GC.KeepAlive(task);
            },
            variant,
            compact: true,
            enabled: enabled);
    }

    private Div CreateLikeButton(PluginMarketItem item, bool compactGhost = false)
    {
        var dark = ThemeStylesheet.IsDark;
        var iconColor = item.Liked
            ? (dark ? "#F07D87" : "#BF3B43")
            : (dark ? "#A4AAB5" : "#59606B");
        var cls = compactGhost
            ? (item.Liked ? "plugin-inline-action plugin-liked" : "plugin-inline-action")
            : (item.Liked ? "btn secondary compact plugin-liked" : "btn secondary compact");

        var btn = new Div
        {
            Class = cls,
            Style = compactGhost ? "padding:0 5px;" : null,
            OnClick = _ =>
            {
                var task = TogglePluginLikeAsync(item);
                GC.KeepAlive(task);
            }
        };
        btn.Attributes["title"] = LocalizationText.Get("点赞好评");
        btn.Children.Add(FluentIcon.Create(item.Liked ? AppIcons.HeartFilled : AppIcons.Heart, compactGhost ? 12 : 13, iconColor));
        btn.Children.Add(new Span(PluginMarketClient.FormatCount(item.LikeCount))
        {
            Style = $"font-size:{(compactGhost ? "11px" : "12px")};line-height:16px;"
        });
        return btn;
    }

    private static Div CreateInlineIconMetric(string iconData, string text)
    {
        var color = ThemeStylesheet.IsDark ? "#A4AAB5" : "#59606B";
        return new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:3px;flex-shrink:0;",
            Children =
            {
                FluentIcon.Create(iconData, 12, color),
                new Span(text) { Style = "font-size:11px;line-height:16px;color:var(--text-muted);white-space:nowrap;" }
            }
        };
    }

    private static string FormatDisplayDate(string? weekDate)
    {
        if (DateTime.TryParse(weekDate, out var dt))
            return dt.ToString("M月d日");
        return DateTime.Now.ToString("M月d日");
    }
}
