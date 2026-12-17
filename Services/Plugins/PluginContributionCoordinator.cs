using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Views.Dialogs;

namespace MacExplorer.Services.Plugins;

public sealed class PluginSidebarItemModel : INotifyPropertyChanged
{
    private int _badgeCount;
    private string? _badgeTooltip;

    public string PluginId { get; init; } = "";
    public string SidebarId { get; init; } = "";
    public string SurfaceId { get; init; } = "main";
    public string Title { get; init; } = "";
    public string IconData { get; init; } = "";
    public string? BadgeAction { get; init; }
    public string VirtualRoute => VirtualPath.BuildPluginPath(PluginId, SurfaceId);

    public int BadgeCount
    {
        get => _badgeCount;
        set
        {
            if (_badgeCount == value) return;
            _badgeCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasBadge)));
        }
    }

    public bool HasBadge => _badgeCount > 0;

    public string? BadgeTooltip
    {
        get => _badgeTooltip;
        set
        {
            if (_badgeTooltip == value) return;
            _badgeTooltip = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BadgeTooltip)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Coordinates host extension points contributed by enabled Wasm plugins:
/// sidebar workspace entries + badges, directory-marker file decorations, and lazy dynamic context menus.
/// </summary>
public sealed class PluginContributionCoordinator : IDisposable
{
    private readonly PluginManager _manager;
    private readonly ConcurrentDictionary<string, (DateTime ExpiresUtc, PluginDecorateDirectoryResult Result)> _decorationCache = new(StringComparer.Ordinal);
    private readonly List<PluginSidebarItemModel> _sidebarItems = [];
    private readonly object _sidebarGate = new();
    private bool _disposed;

    public event Action? SidebarItemsChanged;
    public event Action<string?>? DecorationsInvalidated;
    public event Action<string, string?>? SurfaceRefreshRequested;

    public PluginContributionCoordinator(PluginManager manager)
    {
        _manager = manager;
        _manager.Changed += OnPluginsChanged;
        RebuildSidebarItems();
    }

    public IReadOnlyList<PluginSidebarItemModel> GetSidebarItems()
    {
        lock (_sidebarGate) return _sidebarItems.ToArray();
    }

    public void InvalidateDecorations(string? rootPath = null)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            _decorationCache.Clear();
        }
        else
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
            foreach (var key in _decorationCache.Keys.ToArray())
            {
                if (key.Contains(normalized, StringComparison.Ordinal))
                    _decorationCache.TryRemove(key, out _);
            }
        }
        DecorationsInvalidated?.Invoke(rootPath);
    }

    public void NotifySurfaces(string pluginId, string[]? surfaceIds = null)
    {
        if (surfaceIds is { Length: > 0 })
        {
            foreach (var sid in surfaceIds)
                SurfaceRefreshRequested?.Invoke(pluginId, sid);
        }
        else
        {
            SurfaceRefreshRequested?.Invoke(pluginId, null);
        }
    }

    public async Task RefreshSidebarBadgesAsync(CancellationToken token = default)
    {
        var items = GetSidebarItems();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.BadgeAction)) continue;
            try
            {
                var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";
                var result = await _manager.InvokeServiceAsync(
                    item.PluginId,
                    (session, ct) => session.QuerySidebarBadgeAsync(
                        item.BadgeAction!,
                        new PluginSidebarBadgeRequest(item.SidebarId, culture),
                        TimeSpan.FromSeconds(10),
                        ct),
                    token).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    item.BadgeCount = Math.Max(0, result.Count);
                    item.BadgeTooltip = result.Tooltip;
                });
            }
            catch { /* keep existing count */ }
        }
    }

    /// <summary>
    /// Resolves file badges for a directory from all enabled plugins whose marker files/directories
    /// match the ancestor chain. Zero Wasm calls occur for directories without matching markers.
    /// </summary>
    public async Task<Dictionary<string, PluginFileBadge>> DecorateDirectoryAsync(
        string directoryPath,
        IReadOnlyList<FileSystemEntry> entries,
        CancellationToken token)
    {
        var merged = new Dictionary<string, PluginFileBadge>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(directoryPath) || !Path.IsPathFullyQualified(directoryPath) || entries.Count == 0)
            return merged;

        var entryNames = entries.Where(e => !e.IsVirtual).Select(e => e.Name).ToArray();
        if (entryNames.Length == 0) return merged;
        var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";

        foreach (var plugin in _manager.Plugins)
        {
            if (!plugin.Enabled || plugin.Manifest.Contributions?.FileDecorations is not { } dec)
                continue;

            var markerRoot = FindMarkerRoot(directoryPath, dec.MarkerDirectories, dec.MarkerFiles);
            if (markerRoot == null) continue;

            var cacheKey = $"{plugin.Manifest.Id}|{directoryPath}|{markerRoot}";
            PluginDecorateDirectoryResult? result = null;
            if (_decorationCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresUtc > DateTime.UtcNow)
            {
                result = cached.Result;
            }
            else
            {
                try
                {
                    result = await _manager.InvokeServiceAsync(
                        plugin.Manifest.Id,
                        (session, ct) => session.DecorateDirectoryAsync(
                            dec.Action,
                            new PluginDecorateDirectoryRequest(directoryPath, markerRoot, entryNames, culture),
                            TimeSpan.FromSeconds(10),
                            ct),
                        token).ConfigureAwait(false);
                    var ttl = TimeSpan.FromSeconds(Math.Clamp(dec.TtlSeconds, 1, 60));
                    _decorationCache[cacheKey] = (DateTime.UtcNow + ttl, result);
                }
                catch (OperationCanceledException) { throw; }
                catch { continue; }
            }

            if (result?.Items == null) continue;
            foreach (var (name, badge) in result.Items)
            {
                if (!merged.ContainsKey(name) && !string.IsNullOrWhiteSpace(badge.Text))
                    merged[name] = badge;
            }
        }

        return merged;
    }

    public IReadOnlyList<ContextMenuAction> BuildDynamicContextMenus(
        string scope,
        string directoryPath,
        PluginFile[] files,
        Window? ownerWindow,
        Func<string, Task> navigateFolderAsync,
        Func<string, string, Dictionary<string, JsonElement>?, Task> openSurfaceTabAsync,
        Func<Task> refreshDirectoryAsync,
        CancellationToken lifetimeToken)
    {
        var menus = new List<ContextMenuAction>();
        if (string.IsNullOrWhiteSpace(directoryPath) || !Path.IsPathFullyQualified(directoryPath))
            return menus;

        var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";

        foreach (var plugin in _manager.Plugins)
        {
            if (!plugin.Enabled || plugin.Manifest.Contributions?.ContextMenus is not { Length: > 0 } contributions)
                continue;

            foreach (var contrib in contributions)
            {
                if (!ScopeMatches(contrib.Scope, scope)) continue;
                string? markerRoot = null;
                if (contrib.RequiresMarkers is { Length: > 0 })
                {
                    markerRoot = FindMarkerRoot(directoryPath, contrib.RequiresMarkers, contrib.RequiresMarkers);
                    if (markerRoot == null && files.Length == 1 && files[0].IsDirectory)
                        markerRoot = FindMarkerRoot(files[0].Path, contrib.RequiresMarkers, contrib.RequiresMarkers);
                    if (markerRoot == null) continue;
                }

                var pluginId = plugin.Manifest.Id;
                var menuContrib = contrib;
                var capturedRoot = markerRoot;
                var capturedFiles = files;

                menus.Add(new ContextMenuAction
                {
                    Label = menuContrib.Title,
                    IconSvg = PluginIconCatalog.Resolve(menuContrib.Icon),
                    Tag = $"plugin-menu:{pluginId}:{menuContrib.Id}",
                    SubItems = [new ContextMenuAction { Label = LocalizationText.Get("正在加载…"), IsEnabled = false }],
                    LoadSubItemsAsync = async (ct, _) =>
                    {
                        try
                        {
                            var res = await _manager.InvokeServiceAsync(
                                pluginId,
                                (session, innerCt) => session.LoadDynamicMenuAsync(
                                    menuContrib.DynamicAction,
                                    new PluginDynamicMenuRequest(menuContrib.Id, scope, directoryPath, capturedRoot, capturedFiles, culture),
                                    TimeSpan.FromSeconds(10),
                                    innerCt),
                                ct).ConfigureAwait(false);

                            if (res.Items is not { Length: > 0 })
                                return [new ContextMenuAction { Label = LocalizationText.Get("无可用操作"), IsEnabled = false }];

                            return res.Items.Select(item => BuildMenuItemAction(
                                pluginId, menuContrib.Id, item, directoryPath, capturedRoot, capturedFiles,
                                ownerWindow, navigateFolderAsync, openSurfaceTabAsync, refreshDirectoryAsync, lifetimeToken)).ToArray();
                        }
                        catch (Exception ex)
                        {
                            return [new ContextMenuAction { Label = ex.Message, IsEnabled = false }];
                        }
                    }
                });
            }
        }

        return menus;
    }

    private ContextMenuAction BuildMenuItemAction(
        string pluginId,
        string menuId,
        PluginDynamicMenuItem item,
        string directoryPath,
        string? markerRoot,
        PluginFile[] files,
        Window? ownerWindow,
        Func<string, Task> navigateFolderAsync,
        Func<string, string, Dictionary<string, JsonElement>?, Task> openSurfaceTabAsync,
        Func<Task> refreshDirectoryAsync,
        CancellationToken lifetimeToken)
    {
        if (item.Separator) return ContextMenuAction.Separator;

        return new ContextMenuAction
        {
            Label = item.Label,
            IconSvg = string.IsNullOrWhiteSpace(item.Icon) ? string.Empty : PluginIconCatalog.Resolve(item.Icon),
            IsEnabled = item.Enabled,
            Execute = async () =>
            {
                try
                {
                    if (item.Confirm is { } confirm && ownerWindow != null)
                    {
                        var ok = await new ConfirmDialog(
                            string.IsNullOrWhiteSpace(confirm.Title) ? item.Label : confirm.Title,
                            confirm.Message,
                            string.IsNullOrWhiteSpace(confirm.ConfirmLabel) ? LocalizationText.Get("确定") : confirm.ConfirmLabel,
                            string.IsNullOrWhiteSpace(confirm.CancelLabel) ? LocalizationText.Get("取消") : confirm.CancelLabel)
                            .ShowDialog<bool>(ownerWindow);
                        if (!ok) return;
                    }

                    // Auto-authorize markerRoot when user explicitly clicks a plugin action on it
                    if (!string.IsNullOrWhiteSpace(markerRoot) &&
                        _manager.Plugins.FirstOrDefault(p => p.Manifest.Id == pluginId)?.Manifest.Permissions
                            .Contains(PluginPermissions.WorkspacePick, StringComparer.Ordinal) == true)
                    {
                        _manager.Storage.AddAuthorizedDirectory(pluginId, markerRoot);
                    }

                    switch ((item.Kind ?? "action").ToLowerInvariant())
                    {
                        case "open_folder":
                            if (!string.IsNullOrWhiteSpace(item.TargetPath))
                                await navigateFolderAsync(item.TargetPath);
                            return;
                        case "open_terminal":
                            if (!string.IsNullOrWhiteSpace(item.TargetPath) &&
                                App.Services?.GetService(typeof(IApplicationLauncherService)) is IApplicationLauncherService launcher)
                                await launcher.OpenInTerminalAsync(item.TargetPath);
                            return;
                        case "open_surface_tab":
                            await openSurfaceTabAsync(pluginId, item.SurfaceId ?? "main", item.Payload);
                            return;
                    }

                    var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";
                    var result = await _manager.InvokeServiceAsync(
                        pluginId,
                        (session, ct) => session.InvokeMenuActionAsync(
                            new PluginMenuInvokeRequest(menuId, item.Id, directoryPath, markerRoot, files, item.Payload, culture),
                            TimeSpan.FromSeconds(45),
                            ct),
                        lifetimeToken);

                    if (!string.IsNullOrWhiteSpace(result.InvalidateDecorationsRoot) || result.RefreshDirectory)
                        InvalidateDecorations(result.InvalidateDecorationsRoot ?? markerRoot);

                    if (result.NotifySurfaceIds is { Length: > 0 })
                        NotifySurfaces(pluginId, result.NotifySurfaceIds);
                    else if (result.RefreshDirectory)
                        NotifySurfaces(pluginId);

                    if (result.RefreshDirectory)
                        await refreshDirectoryAsync();

                    if (!string.IsNullOrWhiteSpace(result.Message) && ownerWindow != null)
                    {
                        if (result.Ok) AppToast.ShowSuccess(ownerWindow, result.Message);
                        else AppToast.ShowError(ownerWindow, result.Message);
                    }

                    if (result.OpenSurface is { } surface)
                    {
                        if (string.Equals(surface.Presentation, "tab", StringComparison.OrdinalIgnoreCase))
                        {
                            await openSurfaceTabAsync(pluginId, surface.SurfaceId, item.Payload);
                        }
                        else if (ownerWindow != null)
                        {
                            var surfaceSession = await _manager.OpenSurfaceSessionAsync(pluginId, files, lifetimeToken);
                            var inv = new PluginInvocation(Guid.NewGuid().ToString("N"), menuId, files, surfaceSession.WorkDirectory) { Culture = culture };
                            var roots = string.IsNullOrWhiteSpace(markerRoot) ? new[] { directoryPath } : new[] { markerRoot, directoryPath };
                            var dialog = new PluginSurfaceDialog(surfaceSession, inv, surface, ownsSession: true, lifetimeToken, roots);
                            await dialog.ShowDialog<PluginResult?>(ownerWindow);
                        }
                    }

                    if (result.HostActions is { Length: > 0 })
                    {
                        foreach (var ha in result.HostActions)
                        {
                            if (string.Equals(ha.Type, "open_folder", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ha.Target))
                                await navigateFolderAsync(ha.Target);
                            else if (string.Equals(ha.Type, "open_terminal", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ha.Target) &&
                                     App.Services?.GetService(typeof(IApplicationLauncherService)) is IApplicationLauncherService launcher)
                                await launcher.OpenInTerminalAsync(ha.Target);
                            else if (string.Equals(ha.Type, "navigate_surface", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ha.Target))
                                await openSurfaceTabAsync(pluginId, ha.Target, ha.Payload);
                        }
                    }

                    _ = RefreshSidebarBadgesAsync(lifetimeToken);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    if (ownerWindow != null) AppToast.ShowError(ownerWindow, ex.Message);
                }
            }
        };
    }

    public static string? FindMarkerRoot(string startDirectory, string[]? markerDirs, string[]? markerFiles)
    {
        if (string.IsNullOrWhiteSpace(startDirectory) || !Path.IsPathFullyQualified(startDirectory))
            return null;
        var dir = Path.GetFullPath(startDirectory);
        if (!Directory.Exists(dir)) dir = Path.GetDirectoryName(dir);

        int depth = 0;
        while (!string.IsNullOrEmpty(dir) && depth++ < 32)
        {
            if (DistributionChannel.IsAppStore && !DirectoryAccess.Current.CanAccess(dir))
                return null;

            if (markerDirs != null)
            {
                foreach (var m in markerDirs)
                {
                    if (!string.IsNullOrWhiteSpace(m) && Directory.Exists(Path.Combine(dir, m)))
                        return Path.TrimEndingDirectorySeparator(dir);
                }
            }
            if (markerFiles != null)
            {
                foreach (var m in markerFiles)
                {
                    if (!string.IsNullOrWhiteSpace(m) && File.Exists(Path.Combine(dir, m)))
                        return Path.TrimEndingDirectorySeparator(dir);
                }
            }

            var parent = Path.GetDirectoryName(dir);
            if (string.Equals(parent, dir, StringComparison.Ordinal)) break;
            dir = parent;
        }
        return null;
    }

    private static bool ScopeMatches(string contribScope, string requestedScope)
        => string.Equals(contribScope, "both", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(contribScope, requestedScope, StringComparison.OrdinalIgnoreCase);

    private void OnPluginsChanged()
    {
        if (_disposed) return;
        _decorationCache.Clear();
        RebuildSidebarItems();
        SidebarItemsChanged?.Invoke();
    }

    private void RebuildSidebarItems()
    {
        lock (_sidebarGate)
        {
            var oldCounts = _sidebarItems.ToDictionary(i => $"{i.PluginId}:{i.SidebarId}", i => (i.BadgeCount, i.BadgeTooltip), StringComparer.Ordinal);
            _sidebarItems.Clear();
            foreach (var plugin in _manager.Plugins)
            {
                if (!plugin.Enabled || plugin.Manifest.Contributions?.SidebarItems is not { Length: > 0 } items)
                    continue;
                foreach (var item in items)
                {
                    var key = $"{plugin.Manifest.Id}:{item.Id}";
                    oldCounts.TryGetValue(key, out var prev);
                    _sidebarItems.Add(new PluginSidebarItemModel
                    {
                        PluginId = plugin.Manifest.Id,
                        SidebarId = item.Id,
                        SurfaceId = item.SurfaceId,
                        Title = item.Title,
                        IconData = PluginIconCatalog.Resolve(item.Icon),
                        BadgeAction = item.BadgeAction,
                        BadgeCount = prev.BadgeCount,
                        BadgeTooltip = prev.BadgeTooltip
                    });
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _manager.Changed -= OnPluginsChanged;
        _decorationCache.Clear();
    }
}
