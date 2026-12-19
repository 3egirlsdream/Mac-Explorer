using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.ViewModels;

public sealed record PendingPluginSurfaceLaunch(
    string PluginId,
    string SurfaceId,
    PluginSession? ExistingSession = null,
    PluginInvocation? ExistingInvocation = null,
    PluginSurfaceSchema? InitialSchema = null,
    Dictionary<string, JsonElement>? Payload = null);

public partial class FileListViewModel
{
    private PluginContributionCoordinator? _pluginContributions;
    private PendingPluginSurfaceLaunch? _pendingPluginSurface;
    private string? _activePluginPageTitle;
    private string? _activePluginPageIcon;

    public ObservableCollection<PluginSidebarItemModel> PluginSidebarItems { get; } = [];
    public bool ShowSidebarPluginsSection => PluginSidebarItems.Count > 0;
    public int VisibleSidebarPluginsCount => PluginSidebarItems.Count;
    public bool IsPluginPage => VirtualPath.IsPluginPath(CurrentPath);
    public event Action? PluginSurfaceLaunchRequested;

    internal PluginContributionCoordinator? PluginContributions
        => _pluginContributions ??= App.Services?.GetService(typeof(PluginContributionCoordinator)) as PluginContributionCoordinator;

    internal PluginManager? PluginManagerInstance => _pluginManager;

    private void SubscribePluginContributions()
    {
        var coordinator = PluginContributions;
        if (coordinator == null) return;
        coordinator.SidebarItemsChanged += OnPluginSidebarItemsChanged;
        coordinator.DecorationsInvalidated += OnPluginDecorationsInvalidated;
        SyncPluginSidebarItems();
        coordinator.ScheduleSidebarBadgesRefresh();
    }

    private void UnsubscribePluginContributions()
    {
        if (_pluginContributions == null) return;
        _pluginContributions.SidebarItemsChanged -= OnPluginSidebarItemsChanged;
        _pluginContributions.DecorationsInvalidated -= OnPluginDecorationsInvalidated;
    }

    private void OnPluginSidebarItemsChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed) SyncPluginSidebarItems();
        });
    }

    internal void SyncPluginSidebarItems()
    {
        var coordinator = PluginContributions;
        if (coordinator == null) return;
        var rawItems = coordinator.GetSidebarItems();
        var ordered = ApplyPluginSidebarItemOrder(rawItems);

        bool same = PluginSidebarItems.Count == ordered.Count
            && !ordered.Where((t, i) => !ReferenceEquals(PluginSidebarItems[i], t)).Any();
        if (!same)
        {
            PluginSidebarItems.Clear();
            foreach (var item in ordered) PluginSidebarItems.Add(item);
        }
        OnPropertyChanged(nameof(ShowSidebarPluginsSection));
        OnPropertyChanged(nameof(VisibleSidebarPluginsCount));
    }

    public void MovePluginSidebarItem(string sourceRoute, string anchorRoute, bool afterAnchor)
    {
        if (string.IsNullOrWhiteSpace(sourceRoute) || string.IsNullOrWhiteSpace(anchorRoute) ||
            string.Equals(sourceRoute, anchorRoute, StringComparison.Ordinal))
            return;

        var list = PluginSidebarItems.ToList();
        var sourceIndex = list.FindIndex(i => string.Equals(i.VirtualRoute, sourceRoute, StringComparison.Ordinal));
        if (sourceIndex < 0) return;
        var moving = list[sourceIndex];
        list.RemoveAt(sourceIndex);

        var anchorIndex = list.FindIndex(i => string.Equals(i.VirtualRoute, anchorRoute, StringComparison.Ordinal));
        if (anchorIndex < 0) return;
        var insertIndex = afterAnchor ? anchorIndex + 1 : anchorIndex;
        list.Insert(insertIndex, moving);

        for (var i = 0; i < list.Count; i++)
        {
            var cur = PluginSidebarItems.IndexOf(list[i]);
            if (cur >= 0 && cur != i)
                PluginSidebarItems.Move(cur, i);
        }
        _settingsService?.Set(SidebarPluginItemOrderSettingKey, string.Join(",", list.Select(i => i.VirtualRoute)));
    }

    private List<PluginSidebarItemModel> ApplyPluginSidebarItemOrder(IReadOnlyList<PluginSidebarItemModel> items)
    {
        if (items.Count <= 1) return [.. items];
        var rawOrder = _settingsService?.Get(SidebarPluginItemOrderSettingKey);
        if (string.IsNullOrWhiteSpace(rawOrder)) return [.. items];

        var byRoute = items.ToDictionary(i => i.VirtualRoute, StringComparer.Ordinal);
        var result = new List<PluginSidebarItemModel>(items.Count);
        foreach (var route in rawOrder.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (byRoute.Remove(route, out var match))
                result.Add(match);
        }
        foreach (var item in items)
        {
            if (byRoute.ContainsKey(item.VirtualRoute))
                result.Add(item);
        }
        return result;
    }

    private void OnPluginDecorationsInvalidated(string? rootPath)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (_disposed) return;
            var current = _navigation.CurrentPath;
            if (!Path.IsPathFullyQualified(current)) return;
            if (!string.IsNullOrWhiteSpace(rootPath))
            {
                var norm = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
                if (!string.Equals(current, norm, StringComparison.Ordinal) &&
                    !current.StartsWith(norm + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    return;
            }
            await RefreshAsync();
        });
    }

    public Task OpenPluginSurfaceTabAsync(string pluginId, string surfaceId = "main", Dictionary<string, JsonElement>? payload = null)
    {
        var launch = new PendingPluginSurfaceLaunch(pluginId, surfaceId, Payload: payload);
        var route = VirtualPath.BuildPluginPath(pluginId, surfaceId);
        if (_topLevelWindow is Views.MainWindow mainWindow && !string.Equals(CurrentPath, route, StringComparison.Ordinal))
            return mainWindow.OpenPluginSurfaceTabAsync(pluginId, surfaceId, launch);

        if (string.Equals(CurrentPath, route, StringComparison.Ordinal))
        {
            ApplyPendingPluginSurfaceLaunch(launch);
            return Task.CompletedTask;
        }
        StagePendingPluginSurfaceLaunch(launch);
        return NavigateToAsync(route);
    }

    internal Task OpenPreparedPluginSurfaceTabAsync(PluginSession session, PluginInvocation invocation, PluginSurfaceSchema schema)
    {
        var surfaceId = string.IsNullOrWhiteSpace(schema.SurfaceId) ? "main" : schema.SurfaceId;
        var launch = new PendingPluginSurfaceLaunch(
            session.Manifest.Id, surfaceId, session, invocation, schema);
        var route = VirtualPath.BuildPluginPath(session.Manifest.Id, surfaceId);
        if (_topLevelWindow is Views.MainWindow mainWindow && !string.Equals(CurrentPath, route, StringComparison.Ordinal))
            return mainWindow.OpenPluginSurfaceTabAsync(session.Manifest.Id, surfaceId, launch);

        if (string.Equals(CurrentPath, route, StringComparison.Ordinal))
        {
            ApplyPendingPluginSurfaceLaunch(launch);
            return Task.CompletedTask;
        }
        StagePendingPluginSurfaceLaunch(launch);
        return NavigateToAsync(route);
    }

    internal void StagePendingPluginSurfaceLaunch(PendingPluginSurfaceLaunch launch)
    {
        ReplacePendingPluginSurface(launch);
        if (launch.InitialSchema is { } schema)
        {
            _activePluginPageTitle = string.IsNullOrWhiteSpace(schema.Title)
                ? (launch.ExistingSession?.Manifest.Name ?? LocalizationText.Get("插件页面"))
                : schema.Title;
            _activePluginPageIcon = PluginIconCatalog.Resolve(schema.Icon ?? launch.ExistingSession?.Manifest.Icon);
        }
    }

    internal void ApplyPendingPluginSurfaceLaunch(PendingPluginSurfaceLaunch launch)
    {
        StagePendingPluginSurfaceLaunch(launch);
        PluginSurfaceLaunchRequested?.Invoke();
    }

    private void ReplacePendingPluginSurface(PendingPluginSurfaceLaunch? launch)
    {
        var previous = _pendingPluginSurface;
        _pendingPluginSurface = launch;
        if (previous?.ExistingSession is { } oldSession &&
            !ReferenceEquals(oldSession, launch?.ExistingSession))
        {
            _ = oldSession.DisposeAsync();
        }
    }

    internal void DisposePendingPluginSurface() => ReplacePendingPluginSurface(null);

    internal PendingPluginSurfaceLaunch? ConsumePendingPluginSurface()
    {
        var pending = _pendingPluginSurface;
        _pendingPluginSurface = null;
        return pending;
    }

    public void UpdatePluginPageHeader(string title, string? subtitle = null, string? iconKey = null)
    {
        if (!IsPluginPage) return;
        _activePluginPageTitle = title;
        if (!string.IsNullOrWhiteSpace(iconKey))
            _activePluginPageIcon = PluginIconCatalog.Resolve(iconKey);
        var segments = new ObservableCollection<BreadcrumbSegment>
        {
            new() { DisplayName = title, FullPath = CurrentPath, HasDropdown = false }
        };
        if (!string.IsNullOrWhiteSpace(subtitle))
            segments.Add(new BreadcrumbSegment { DisplayName = subtitle, FullPath = CurrentPath, HasDropdown = false });
        _navigation.Breadcrumbs = segments;
        OnPropertyChanged(nameof(CurrentLocationTitle));
        OnPropertyChanged(nameof(CurrentLocationIcon));
    }

    internal string ResolvePluginRouteTitle(string path)
    {
        if (!string.IsNullOrWhiteSpace(_activePluginPageTitle) && string.Equals(path, CurrentPath, StringComparison.Ordinal))
            return _activePluginPageTitle;
        if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId))
        {
            var sidebar = PluginSidebarItems.FirstOrDefault(s =>
                string.Equals(s.PluginId, pluginId, StringComparison.Ordinal) &&
                string.Equals(s.SurfaceId, surfaceId, StringComparison.Ordinal));
            if (sidebar != null) return sidebar.Title;
            var plugin = _pluginManager?.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
            if (plugin != null) return plugin.Manifest.Name;
        }
        return LocalizationText.Get("插件页面");
    }

    internal string ResolvePluginRouteIcon(string path)
    {
        if (!string.IsNullOrWhiteSpace(_activePluginPageIcon) && string.Equals(path, CurrentPath, StringComparison.Ordinal))
            return _activePluginPageIcon;
        if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId))
        {
            var sidebar = PluginSidebarItems.FirstOrDefault(s =>
                string.Equals(s.PluginId, pluginId, StringComparison.Ordinal) &&
                string.Equals(s.SurfaceId, surfaceId, StringComparison.Ordinal));
            if (sidebar != null) return sidebar.IconData;
            var plugin = _pluginManager?.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pluginId, StringComparison.Ordinal));
            if (plugin != null) return PluginIconCatalog.Resolve(plugin.Manifest.Icon);
        }
        return PluginIconCatalog.Resolve("plugin");
    }

    private void NavigateToPluginPage(string path)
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
        _navigation.CurrentPath = path;
        var title = ResolvePluginRouteTitle(path);
        _navigation.Breadcrumbs = new ObservableCollection<BreadcrumbSegment>
        {
            new() { DisplayName = title, FullPath = path, HasDropdown = false }
        };
        _navigation.UpdateHistoryForSentinelPath(path);
        ApplyEntries([]);
        ClearSelection();
        IsDirectoryLoading = IsLoading = false;
        StatusText = title;
        OnPropertyChanged(nameof(CurrentLocationTitle));
        OnPropertyChanged(nameof(CurrentLocationIcon));
    }

    private async Task ResolvePluginDecorationsAsync(DirectoryWork work)
    {
        var coordinator = PluginContributions;
        if (coordinator == null) return;
        try
        {
            work.Token.ThrowIfCancellationRequested();
            var directoryPath = _navigation.CurrentPath;
            if (!Path.IsPathFullyQualified(directoryPath) || Entries.Count == 0) return;
            // Snapshot the read-only array reference instead of cloning 100k items on the UI thread.
            IReadOnlyList<FileSystemEntry> snapshot = Entries;
            var badges = await Task.Run(() => coordinator.DecorateDirectoryAsync(directoryPath, snapshot, work.Token), work.Token).ConfigureAwait(false);
            if (badges.Count == 0 || !IsCurrentDirectoryWork(work)) return;

            var matched = await Task.Run(() =>
            {
                var updates = new List<(FileSystemEntry Entry, MacExplorer.PluginSdk.PluginFileBadge? Badge)>();
                for (var i = 0; i < snapshot.Count; i++)
                {
                    var entry = snapshot[i];
                    if (badges.TryGetValue(entry.Name, out var badge))
                        updates.Add((entry, badge));
                    else if (entry.PluginBadgeText != null)
                        updates.Add((entry, null));
                }
                return updates;
            }, work.Token).ConfigureAwait(false);
            if (matched.Count == 0 || !IsCurrentDirectoryWork(work)) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentDirectoryWork(work)) return;
                foreach (var (entry, badge) in matched)
                {
                    entry.PluginBadgeText = badge?.Text;
                    entry.PluginBadgeColor = badge?.Color;
                    entry.PluginBadgeTooltip = badge?.Tooltip;
                }
            });
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private IReadOnlyList<ContextMenuAction> BuildDynamicPluginMenusForBackground()
    {
        var coordinator = PluginContributions;
        var currentPath = _navigation.CurrentPath;
        if (coordinator == null || IsTrashActive || IsArchiveView || !Path.IsPathFullyQualified(currentPath))
            return [];
        return coordinator.BuildDynamicContextMenus(
            "background",
            currentPath,
            [new PluginFile(currentPath, "local", IsDirectory: true)],
            _topLevelWindow,
            path => NavigateToAsync(path),
            (pluginId, surfaceId, payload) => OpenPluginSurfaceTabAsync(pluginId, surfaceId, payload),
            RefreshAsync,
            _pluginLifetime.Token);
    }
}
