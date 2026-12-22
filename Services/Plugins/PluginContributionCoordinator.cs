using System.ComponentModel;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins.Capabilities;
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
public sealed class PluginContributionCoordinator : IDisposable, IIdleMemoryCache
{
    private const int MaxDecorationCacheEntries = 512;
    private const long MaxDecorationCacheBytes = 32L * 1024 * 1024;
    private static readonly TimeSpan BadgeWarmDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MinSidebarBadgeRefreshInterval = TimeSpan.FromSeconds(15);

    private sealed class DecorationCacheEntry(
        DateTime expiresUtc,
        DateTime lastUsedUtc,
        PluginDecorateDirectoryResult result,
        long bytes)
    {
        internal DateTime ExpiresUtc { get; } = expiresUtc;
        internal DateTime LastUsedUtc { get; set; } = lastUsedUtc;
        internal PluginDecorateDirectoryResult Result { get; } = result;
        internal long Bytes { get; } = bytes;
    }

    private readonly PluginManager _manager;
    private readonly Dictionary<string, DecorationCacheEntry> _decorationCache = new(PlatformPath.Comparer);
    private readonly List<PluginSidebarItemModel> _sidebarItems = [];
    private readonly object _sidebarGate = new();
    private readonly object _decorationGate = new();
    private readonly object _badgeRefreshGate = new();
    private readonly long _maxDecorationCacheBytes;
    private CancellationTokenSource? _badgeRefreshCts;
    private Task? _badgeRefreshTask;
    private DateTime _lastSidebarBadgeRefreshUtc = DateTime.MinValue;
    private long _decorationBytes;
    private string _lastDecorationSignature = "";
    private volatile bool _disposed;

    internal int DecorationCacheCount
    {
        get
        {
            lock (_decorationGate) return _decorationCache.Count;
        }
    }

    internal long DecorationCacheBytes
    {
        get
        {
            lock (_decorationGate) return _decorationBytes;
        }
    }

    public event Action? SidebarItemsChanged;
    public event Action<string?>? DecorationsInvalidated;
    public event Action<string, string?>? SurfaceRefreshRequested;

    public PluginContributionCoordinator(PluginManager manager) : this(manager, MaxDecorationCacheBytes) { }

    internal PluginContributionCoordinator(PluginManager manager, long maxDecorationCacheBytes)
    {
        _manager = manager;
        _maxDecorationCacheBytes = Math.Max(1, maxDecorationCacheBytes);
        _manager.Changed += OnPluginsChanged;
        MemoryCacheMaintenance.Register(this);
        _lastDecorationSignature = BuildDecorationSignature();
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
            ClearDecorationCache();
        }
        else
        {
            var normalized = PlatformPath.Normalize(rootPath);
            lock (_decorationGate)
            {
                foreach (var key in _decorationCache.Keys.ToArray())
                {
                    if (key.Contains(normalized, PlatformPath.Comparison))
                        RemoveDecorationEntryLocked(key);
                }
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

    public void ScheduleSidebarBadgesRefresh(TimeSpan? delay = null)
    {
        lock (_badgeRefreshGate)
        {
            if (_disposed || _badgeRefreshTask is { IsCompleted: false }) return;
            var now = DateTime.UtcNow;
            if (delay == null && now - _lastSidebarBadgeRefreshUtc < MinSidebarBadgeRefreshInterval)
                return;
            var cts = new CancellationTokenSource();
            _badgeRefreshCts?.Dispose();
            _badgeRefreshCts = cts;
            _badgeRefreshTask = RunScheduledSidebarBadgeRefreshAsync(delay ?? BadgeWarmDelay, cts);
        }
    }

    private async Task RunScheduledSidebarBadgeRefreshAsync(TimeSpan delay, CancellationTokenSource cts)
    {
        try
        {
            await Task.Yield();
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, cts.Token).ConfigureAwait(false);
            if (delay > TimeSpan.Zero)
            {
                lock (_badgeRefreshGate)
                    if (DateTime.UtcNow - _lastSidebarBadgeRefreshUtc < MinSidebarBadgeRefreshInterval) return;
            }
            await RefreshSidebarBadgesAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
        finally
        {
            lock (_badgeRefreshGate)
            {
                if (ReferenceEquals(_badgeRefreshCts, cts))
                {
                    _badgeRefreshCts = null;
                    _badgeRefreshTask = null;
                }
            }
            cts.Dispose();
        }
    }

    public async Task RefreshSidebarBadgesAsync(CancellationToken token = default)
    {
        var items = GetSidebarItems();
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.BadgeAction))
            {
                try
                {
                    await _manager.PrewarmServiceSessionAsync(item.PluginId, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                continue;
            }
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
            catch (OperationCanceledException) { throw; }
            catch { /* keep existing count */ }
        }
        lock (_badgeRefreshGate)
            _lastSidebarBadgeRefreshUtc = DateTime.UtcNow;
    }

    private async Task RefreshSidebarBadgesBestEffortAsync(CancellationToken token)
    {
        try { await RefreshSidebarBadgesAsync(token).ConfigureAwait(false); }
        catch { }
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

            var normalizedDir = PlatformPath.Normalize(directoryPath);
            var normalizedRoot = PlatformPath.Normalize(markerRoot);
            var cacheKey = $"{plugin.Manifest.Id}|{normalizedDir}|{normalizedRoot}";
            PluginDecorateDirectoryResult? result = null;
            if (TryGetDecorationResult(cacheKey, DateTime.UtcNow, out var cachedResult))
            {
                result = cachedResult;
            }
            else
            {
                try
                {
                    result = await _manager.InvokeServiceAsync(
                        plugin.Manifest.Id,
                        (session, ct) => session.DecorateDirectoryAsync(
                            dec.Action,
                            new PluginDecorateDirectoryRequest(normalizedDir, normalizedRoot, entryNames, culture)
                            {
                                RelativeDirectory = PluginPathOperations.ComputeRelativeDirectory(normalizedRoot, normalizedDir),
                                Platform = PluginPathOperations.CurrentPlatformName()
                            },
                            TimeSpan.FromSeconds(10),
                            ct),
                        token).ConfigureAwait(false);
                    var ttl = TimeSpan.FromSeconds(Math.Clamp(dec.TtlSeconds, 1, 60));
                    CacheDecorationResult(cacheKey, result, ttl);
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

    internal bool CacheDecorationResult(
        string cacheKey,
        PluginDecorateDirectoryResult result,
        TimeSpan ttl,
        DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var bytes = EstimateDecorationBytes(cacheKey, result);
        if (_disposed || bytes > _maxDecorationCacheBytes) return false;
        lock (_decorationGate)
        {
            if (_disposed) return false;
            RemoveDecorationEntryLocked(cacheKey);
            _decorationCache[cacheKey] = new DecorationCacheEntry(now + ttl, now, result, bytes);
            _decorationBytes += bytes;
            TrimDecorationCacheLocked(now, MaxDecorationCacheEntries);
        }
        return true;
    }

    private bool TryGetDecorationResult(string cacheKey, DateTime now, out PluginDecorateDirectoryResult? result)
    {
        lock (_decorationGate)
        {
            if (!_decorationCache.TryGetValue(cacheKey, out var entry))
            {
                result = null;
                return false;
            }
            if (entry.ExpiresUtc <= now)
            {
                RemoveDecorationEntryLocked(cacheKey);
                result = null;
                return false;
            }
            entry.LastUsedUtc = now;
            result = entry.Result;
            return true;
        }
    }

    private void TrimDecorationCache(DateTime now, int maxEntries)
    {
        lock (_decorationGate) TrimDecorationCacheLocked(now, maxEntries);
    }

    private void TrimDecorationCacheLocked(DateTime now, int maxEntries)
    {
        foreach (var item in _decorationCache.Where(kv => kv.Value.ExpiresUtc <= now).ToArray())
            RemoveDecorationEntryLocked(item.Key);
        if (maxEntries <= 0) maxEntries = MaxDecorationCacheEntries;
        while (_decorationCache.Count > maxEntries || _decorationBytes > _maxDecorationCacheBytes)
        {
            if (_decorationCache.Count == 0) break;
            var oldest = _decorationCache
                .OrderBy(kv => kv.Value.LastUsedUtc)
                .ThenBy(kv => kv.Value.ExpiresUtc)
                .First();
            RemoveDecorationEntryLocked(oldest.Key);
        }
    }

    private void RemoveDecorationEntryLocked(string cacheKey)
    {
        if (_decorationCache.Remove(cacheKey, out var removed))
            _decorationBytes = Math.Max(0, _decorationBytes - removed.Bytes);
    }

    private void ClearDecorationCache()
    {
        lock (_decorationGate)
        {
            _decorationCache.Clear();
            _decorationBytes = 0;
        }
    }

    private static long EstimateDecorationBytes(string cacheKey, PluginDecorateDirectoryResult result)
    {
        long bytes = 192L + cacheKey.Length * 2L;
        if (!string.IsNullOrEmpty(result.RepoRoot))
            bytes += 64L + result.RepoRoot.Length * 2L;
        if (result.Items == null) return bytes;
        foreach (var (name, badge) in result.Items)
        {
            bytes += 256L + (name.Length + badge.Text.Length + badge.Color.Length) * 2L;
            if (!string.IsNullOrEmpty(badge.Tooltip))
                bytes += 64L + badge.Tooltip.Length * 2L;
        }
        return bytes;
    }

    void IIdleMemoryCache.TrimMemory(DateTime unusedBefore)
    {
        var now = DateTime.UtcNow;
        if (now - unusedBefore <= TimeSpan.FromSeconds(5))
            ClearDecorationCache();
        else
            TrimDecorationCache(now, MaxDecorationCacheEntries);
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
                                    new PluginDynamicMenuRequest(menuContrib.Id, scope, directoryPath, capturedRoot, capturedFiles, culture)
                                    {
                                        RelativeDirectory = PluginPathOperations.ComputeRelativeDirectory(capturedRoot, directoryPath),
                                        Platform = PluginPathOperations.CurrentPlatformName()
                                    },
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
                            new PluginMenuInvokeRequest(menuId, item.Id, directoryPath, markerRoot, files, item.Payload, culture)
                            {
                                RelativeDirectory = PluginPathOperations.ComputeRelativeDirectory(markerRoot, directoryPath),
                                Platform = PluginPathOperations.CurrentPlatformName()
                            },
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

                    var surfaceToOpen = result.OpenSurfaceV2
                        ?? (result.OpenSurface is { } legacySurface ? SurfaceV1ToV2Adapter.ConvertSchema(legacySurface) : null);
                    if (surfaceToOpen != null)
                    {
                        if (string.Equals(surfaceToOpen.Presentation, "tab", StringComparison.OrdinalIgnoreCase))
                        {
                            await openSurfaceTabAsync(pluginId, surfaceToOpen.SurfaceId, item.Payload);
                        }
                        else if (ownerWindow != null)
                        {
                            var surfaceSession = await _manager.OpenSurfaceSessionAsync(pluginId, files, lifetimeToken);
                            try
                            {
                                var inv = new PluginInvocation(Guid.NewGuid().ToString("N"), menuId, files, surfaceSession.WorkDirectory) { Culture = culture };
                                var roots = string.IsNullOrWhiteSpace(markerRoot) ? new[] { directoryPath } : new[] { markerRoot, directoryPath };
                                var dialog = new PluginSurfaceDialog(surfaceSession, inv, surfaceToOpen, ownsSession: false, lifetimeToken, roots);
                                await dialog.ShowDialog<PluginResult?>(ownerWindow);
                            }
                            finally
                            {
                                await surfaceSession.DisposeAsync();
                            }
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

                    _ = RefreshSidebarBadgesBestEffortAsync(lifetimeToken);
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
                        return PlatformPath.Normalize(dir);
                }
            }
            if (markerFiles != null)
            {
                foreach (var m in markerFiles)
                {
                    if (!string.IsNullOrWhiteSpace(m) && File.Exists(Path.Combine(dir, m)))
                        return PlatformPath.Normalize(dir);
                }
            }

            var parent = Path.GetDirectoryName(dir);
            if (PlatformPath.PathsEqual(parent, dir)) break;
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
        var nextDecorationSig = BuildDecorationSignature();
        if (!string.Equals(_lastDecorationSignature, nextDecorationSig, StringComparison.Ordinal))
        {
            _lastDecorationSignature = nextDecorationSig;
            ClearDecorationCache();
        }
        if (RebuildSidebarItems())
            SidebarItemsChanged?.Invoke();
    }

    private string BuildDecorationSignature()
    {
        var sb = new System.Text.StringBuilder();
        foreach (var plugin in _manager.Plugins)
        {
            if (!plugin.Enabled || plugin.Manifest.Contributions?.FileDecorations is not { } dec)
                continue;
            sb.Append(plugin.Manifest.Id).Append('@').Append(plugin.Manifest.Version)
              .Append('|').Append(dec.Action).Append('|').Append(dec.TtlSeconds).Append('|');
            if (dec.MarkerDirectories != null)
                sb.Append(string.Join(",", dec.MarkerDirectories));
            sb.Append('|');
            if (dec.MarkerFiles != null)
                sb.Append(string.Join(",", dec.MarkerFiles));
            sb.Append(';');
        }
        return sb.ToString();
    }

    private bool RebuildSidebarItems()
    {
        lock (_sidebarGate)
        {
            var existingByKey = _sidebarItems.ToDictionary(
                i => $"{i.PluginId}:{i.SidebarId}",
                StringComparer.Ordinal);
            var next = new List<PluginSidebarItemModel>();
            foreach (var plugin in _manager.Plugins)
            {
                if (!plugin.Enabled || plugin.Manifest.Contributions?.SidebarItems is not { Length: > 0 } items)
                    continue;
                foreach (var item in items)
                {
                    var key = $"{plugin.Manifest.Id}:{item.Id}";
                    var iconData = PluginIconCatalog.Resolve(item.Icon);
                    if (existingByKey.TryGetValue(key, out var existing) &&
                        string.Equals(existing.SurfaceId, item.SurfaceId, StringComparison.Ordinal) &&
                        string.Equals(existing.Title, item.Title, StringComparison.Ordinal) &&
                        string.Equals(existing.IconData, iconData, StringComparison.Ordinal) &&
                        string.Equals(existing.BadgeAction, item.BadgeAction, StringComparison.Ordinal))
                    {
                        next.Add(existing);
                        continue;
                    }
                    next.Add(new PluginSidebarItemModel
                    {
                        PluginId = plugin.Manifest.Id,
                        SidebarId = item.Id,
                        SurfaceId = item.SurfaceId,
                        Title = item.Title,
                        IconData = iconData,
                        BadgeAction = item.BadgeAction,
                        BadgeCount = existing?.BadgeCount ?? 0,
                        BadgeTooltip = existing?.BadgeTooltip
                    });
                }
            }

            if (_sidebarItems.Count == next.Count &&
                !next.Where((item, i) => !ReferenceEquals(_sidebarItems[i], item)).Any())
            {
                return false;
            }

            _sidebarItems.Clear();
            _sidebarItems.AddRange(next);
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _manager.Changed -= OnPluginsChanged;
        ClearDecorationCache();
        CancellationTokenSource? badgeCts;
        lock (_badgeRefreshGate)
        {
            badgeCts = _badgeRefreshCts;
            _badgeRefreshCts = null;
            if (_badgeRefreshTask == null) badgeCts?.Dispose();
        }
        try { badgeCts?.Cancel(); } catch { }
    }
}
