using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    // Settings tabs have a virtual CurrentPath. The shell supplies the real directory
    // that was active before opening settings, rather than guessing a home/default root.
    public Func<string?>? FolderSizeDirectoryProvider { get; set; }

    private IFolderSizeService? _maintenanceFolderSizeService;
    private int _maintenanceFolderSizeInvalidationPending;
    private CancellationTokenSource? _maintenanceDatabaseCts;
    private long _maintenanceDatabaseGeneration;
    private string? _maintenanceDatabaseStatus;
    private long? _maintenanceDatabaseModal;
    private string? _maintenanceSelectedSearchLocation;
    private bool _maintenancePickingSearchLocations;
    private Task? _maintenanceLastActionTask;

    internal Func<string, bool>? MaintenanceDirectoryExistsOverride { get; set; }
    internal Func<bool, CancellationToken, Task<(DatabaseStorageStatus? Status, long DerivedFilenameCacheCount)>>? MaintenanceDatabaseInspectionOverride { get; set; }
    internal string? MaintenanceDatabaseStatusForTest => _maintenanceDatabaseStatus;
    internal Task WaitMaintenanceActionForTestAsync() => Volatile.Read(ref _maintenanceLastActionTask) ?? Task.CompletedTask;

    // Called by main view's section transition and mount. Do not start work while
    // the constructor merely materializes a declarative Settings node.
    private void ActivateMaintenanceSection(string section)
    {
        if (!string.Equals(section, "display", StringComparison.Ordinal))
            DetachFolderSizeMaintenance();
        if (!string.Equals(section, "search", StringComparison.Ordinal))
        {
            CancelMaintenanceDatabaseRefresh();
            DetachMaintenanceDatabaseModal();
        }
        if (!IsOwnerActive) return;
        if (string.Equals(section, "display", StringComparison.Ordinal))
        {
            var service = _services.GetService<IFolderSizeService>();
            if (!ReferenceEquals(service, _maintenanceFolderSizeService))
            {
                DetachFolderSizeMaintenance();
                _maintenanceFolderSizeService = service;
                if (service != null)
                {
                    service.StateChanged += OnMaintenanceFolderSizeStateChanged;
                    service.SizesUpdated += OnMaintenanceFolderSizesUpdated;
                }
            }
        }
        if (string.Equals(section, "search", StringComparison.Ordinal))
            _ = RefreshMaintenanceDatabaseStatusAsync();
    }

    private void DisposeMaintenanceActions()
    {
        DetachFolderSizeMaintenance();
        CancelMaintenanceDatabaseRefresh();
        DetachMaintenanceDatabaseModal();
    }

    private void DetachFolderSizeMaintenance()
    {
        if (_maintenanceFolderSizeService is { } service)
        {
            service.StateChanged -= OnMaintenanceFolderSizeStateChanged;
            service.SizesUpdated -= OnMaintenanceFolderSizesUpdated;
            _maintenanceFolderSizeService = null;
        }
    }

    private void OnMaintenanceFolderSizesUpdated(IReadOnlyList<string> _) => OnMaintenanceFolderSizeStateChanged();

    private void OnMaintenanceFolderSizeStateChanged()
    {
        if (Interlocked.Exchange(ref _maintenanceFolderSizeInvalidationPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _maintenanceFolderSizeInvalidationPending, 0);
            if (IsOwnerActive && string.Equals(_section, "display", StringComparison.Ordinal))
                InvalidateIfMounted();
        });
    }

    internal static string? NormalizeMaintenanceDirectory(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var path = rawPath.Trim();
        if (!Path.IsPathFullyQualified(path) || VirtualPath.IsRemotePath(path)
            || VirtualPath.IsHomePath(path) || ArchivePathHelper.IsArchivePath(path)
            || AiPathHelper.IsAiPath(path) || VirtualPath.IsPluginPath(path))
            return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        { return null; }
    }

    private string? ResolveMaintenanceFolderSizeDirectory()
    {
        var supplied = FolderSizeDirectoryProvider != null
            ? FolderSizeDirectoryProvider()
            : _fileList?.CurrentPath;
        var path = NormalizeMaintenanceDirectory(supplied);
        if (path == null) return null;
        return (MaintenanceDirectoryExistsOverride?.Invoke(path) ?? Directory.Exists(path)) ? path : null;
    }

    internal bool RecalculateMaintenanceFolderSize()
    {
        var service = _services.GetService<IFolderSizeService>();
        if (service?.IsEnabled != true || ResolveMaintenanceFolderSizeDirectory() is not { } path)
            return false;
        service.RecalculateDirectory(path);
        InvalidateIfMounted();
        return true;
    }

    internal bool ClearMaintenanceFolderSizeCache()
    {
        var service = _services.GetService<IFolderSizeService>();
        if (service?.IsEnabled != true) return false;
        service.ClearCache();
        InvalidateIfMounted();
        return true;
    }

    internal (string Text, string? Tooltip) GetMaintenanceFolderSizeStatus()
    {
        var service = _services.GetService<IFolderSizeService>();
        if (service?.IsEnabled != true)
            return (Loc("settings.folder_size.status_off"), null);
        var stats = service.GetStats();
        if (!string.IsNullOrEmpty(stats.ActivePath))
        {
            var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(stats.ActivePath));
            return (Loc("settings.folder_size.status_running", stats.CachedCount, stats.QueuedCount,
                string.IsNullOrEmpty(name) ? stats.ActivePath : name), stats.ActivePath);
        }
        return (Loc("settings.folder_size.status_idle", stats.CachedCount, stats.DirtyCount), null);
    }

    internal Div BuildFolderSizeStatusRow()
    {
        var service = _services.GetService<IFolderSizeService>();
        var (text, tooltip) = GetMaintenanceFolderSizeStatus();
        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;padding:12px 16px;min-height:48px;" };
        row.Attributes["data-role"] = "folder-size-status-row";
        var status = new Span(text)
        {
            Style = "font-size:12px;color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;"
        };
        status.Attributes["data-role"] = "folder-size-status";
        status.Attributes["data-text"] = text;
        if (tooltip != null) status.Attributes["title"] = tooltip;
        row.Children.Add(status);
        var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;" };
        var recalculate = GlobalControls.Button(Loc("settings.folder_size.recalculate"),
            () => RecalculateMaintenanceFolderSize(), "secondary", compact: true,
            enabled: service?.IsEnabled == true && ResolveMaintenanceFolderSizeDirectory() != null);
        recalculate.Attributes["data-role"] = "folder-size-recalculate";
        var clear = GlobalControls.Button(Loc("settings.folder_size.clear_cache"),
            () => ClearMaintenanceFolderSizeCache(), "ghost", compact: true, enabled: service?.IsEnabled == true);
        clear.Attributes["data-role"] = "folder-size-clear-cache";
        actions.Children.Add(recalculate);
        actions.Children.Add(clear);
        row.Children.Add(actions);
        return row;
    }

    // The authorized picker is the production entry; no arbitrary typed path, no scope
    // fallback, and no Directory.Exists or traversal of chosen directories here.
    internal async Task PickMaintenanceSearchLocationsAsync(IGlobalSearchScopeService? scopeService)
    {
        if (scopeService == null || _maintenancePickingSearchLocations || _isUnmounted
            || !string.Equals(_section, "search", StringComparison.Ordinal))
            return;
        var storage = ResolveStorageProvider();
        if (storage?.CanPickFolder != true) return;
        _maintenancePickingSearchLocations = true;
        InvalidateIfMounted();
        IReadOnlyList<IStorageFolder>? folders = null;
        try
        {
            folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc("添加搜索位置"),
                AllowMultiple = true
            });
            if (_isUnmounted || !string.Equals(_section, "search", StringComparison.Ordinal)) return;
            var selected = folders.Select(folder =>
            {
                var path = folder.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(path) && folder.Path is { IsFile: true } uri)
                    path = uri.LocalPath;
                return path;
            }).ToArray();
            await AddMaintenanceSearchLocationsAsync(scopeService, selected);
        }
        catch (Exception ex)
        {
            if (!_isUnmounted && string.Equals(_section, "search", StringComparison.Ordinal))
                _searchStatus = ex.Message;
        }
        finally
        {
            if (folders != null)
                foreach (var folder in folders)
                    folder.Dispose();
            _maintenancePickingSearchLocations = false;
            InvalidateIfMounted();
        }
    }

    internal async Task<bool> AddMaintenanceSearchLocationsAsync(IGlobalSearchScopeService scopeService,
        IEnumerable<string?> selected)
    {
        var existing = scopeService.CustomFolders.ToArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new List<string>(existing.Length);
        foreach (var path in existing)
        {
            // Preserve pre-existing entries, but use normalized identities for deduplication.
            var normalized = NormalizeMaintenanceDirectory(path);
            if (seen.Add(normalized ?? path)) next.Add(path);
        }
        var added = false;
        foreach (var path in selected)
        {
            var normalized = NormalizeMaintenanceDirectory(path);
            if (normalized == null || !seen.Add(normalized)) continue;
            next.Add(normalized);
            added = true;
        }
        if (!added) return false;
        CancelPendingNtfsIndexRequest();
        scopeService.SetCustomFolders(next);
        _searchStatus = null;
        InvalidateIfMounted();
        await EnsureSearchIndexCoordinator().SyncCustomRootsAsync(GetSearchViewToken());
        return true;
    }

    internal async Task<bool> RemoveMaintenanceSearchLocationAsync(IGlobalSearchScopeService? scopeService, string? path)
    {
        var identity = NormalizeMaintenanceDirectory(path);
        if (scopeService == null || identity == null) return false;
        var existing = scopeService.CustomFolders.ToArray();
        var next = existing.Where(p => !string.Equals(NormalizeMaintenanceDirectory(p) ?? p,
            identity, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (next.Length == existing.Length) return false;
        CancelPendingNtfsIndexRequest();
        scopeService.SetCustomFolders(next);
        if (string.Equals(_maintenanceSelectedSearchLocation, path, StringComparison.OrdinalIgnoreCase))
            _maintenanceSelectedSearchLocation = null;
        _searchStatus = null;
        InvalidateIfMounted();
        await EnsureSearchIndexCoordinator().SyncCustomRootsAsync(GetSearchViewToken());
        return true;
    }

    internal Div BuildSearchLocationPickerButton(IGlobalSearchScopeService? scopeService)
    {
        var button = GlobalControls.Button(null,
            () => Volatile.Write(ref _maintenanceLastActionTask, PickMaintenanceSearchLocationsAsync(scopeService)),
            "secondary", compact: true, iconPath: AppIcons.Plus, iconSize: 16,
            title: Loc("ui.232"), isIconOnly: true, enabled: scopeService != null && !_maintenancePickingSearchLocations);
        button.Attributes["data-role"] = "search-location-add-btn";
        button.Attributes["aria-label"] = Loc("ui.232");
        return button;
    }

    internal Div BuildSearchLocationSection(IGlobalSearchScopeService? scopeService)
    {
        var folders = scopeService?.CustomFolders.ToArray() ?? [];
        var rows = new List<Node>();
        if (folders.Length == 0)
        {
            _maintenanceSelectedSearchLocation = null;
            var empty = new Div { Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;padding:36px 24px;" };
            var icon = new Div { Style = "width:52px;height:52px;border-radius:14px;background:var(--surface-muted);display:flex;align-items:center;justify-content:center;" };
            icon.Children.Add(FluentIcon.Create(AppIcons.Folder, 26, "#2463D4"));
            empty.Children.Add(icon);
            empty.Children.Add(new Span(Loc("ui.170")) { Style = "font-size:13px;color:var(--text-primary);" });
            empty.Children.Add(new Span(Loc("ui.233")) { Style = "font-size:12px;color:var(--text-secondary);text-align:center;" });
            empty.Attributes["data-role"] = "search-locations-empty";
            rows.Add(empty);
        }
        else
        {
            if (!folders.Any(p => string.Equals(p, _maintenanceSelectedSearchLocation, StringComparison.OrdinalIgnoreCase)))
                _maintenanceSelectedSearchLocation = null;
            var list = new Div { Style = "display:flex;flex-direction:column;max-height:176px;overflow-y:auto;" };
            foreach (var path in folders)
            {
                var selected = string.Equals(_maintenanceSelectedSearchLocation, path, StringComparison.OrdinalIgnoreCase);
                var row = new Div
                {
                    Class = "settings-row",
                    Style = $"min-height:36px;padding:7px 14px;display:flex;flex-direction:row;align-items:center;gap:12px;cursor:pointer;{(selected ? "background:var(--interaction-selected);" : "")}",
                    TabIndex = 0,
                    OnClick = _ => { _maintenanceSelectedSearchLocation = path; InvalidateIfMounted(); },
                    OnKeyDown = e =>
                    {
                        if (!IsActivationKey(e.Key)) return;
                        e.PreventDefault();
                        _maintenanceSelectedSearchLocation = path;
                        InvalidateIfMounted();
                    }
                };
                row.Attributes["data-role"] = "search-location-row";
                row.Attributes["data-path"] = path;
                row.Attributes["aria-selected"] = selected ? "true" : "false";
                row.Children.Add(FluentIcon.Create(AppIcons.Folder, 18, "#2463D4"));
                var text = new Span(SanitizePath(path))
                {
                    Style = "font-size:13px;flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;color:var(--text-primary);"
                };
                text.Attributes["title"] = path;
                row.Children.Add(text);
                list.Children.Add(row);
            }
            rows.Add(AppScrollArea.Wrap(list, key: "search-location-list"));
        }

        var footer = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;margin-top:4px;" };
        var selectedPath = _maintenanceSelectedSearchLocation;
        var remove = GlobalControls.Button(null,
            () => Volatile.Write(ref _maintenanceLastActionTask, RemoveMaintenanceSearchLocationAsync(scopeService, selectedPath)),
            "secondary", compact: true, iconPath: AppIcons.Subtract, iconSize: 16,
            title: Loc("ui.239"), isIconOnly: true, enabled: selectedPath != null);
        remove.Attributes["data-role"] = "search-location-remove-btn";
        remove.Attributes["aria-label"] = Loc("ui.239");
        if (selectedPath != null) remove.Attributes["data-path"] = selectedPath;
        footer.Children.Add(remove);
        footer.Children.Add(new Span(Loc("ui.253")) { Style = "font-size:12px;color:var(--text-secondary);" });
        return BuildSection(Loc("ui.190"), BuildGroup(rows.ToArray()), footer);
    }

    internal static string FormatMaintenanceDatabaseStatus(DatabaseStorageStatus? status, long derivedCount,
        bool fastBackendActive, Func<string, object?[], string> localize)
    {
        if (!status.HasValue) return "";
        var s = status.Value;
        var total = FileListStatusFormatter.FormatBytes(s.TotalBytes);
        var free = FileListStatusFormatter.FormatBytes(s.FreeBytes);
        var text = s.IsIncremental
            ? s.FreeBytes >= 16L * 1024 * 1024
                ? localize("storage.status.incremental_reclaimable", [total, free])
                : localize("storage.status.incremental", [total])
            : s.FreeBytes > 0
                ? localize("storage.status.legacy_reclaimable", [total, free])
                : localize("storage.status.legacy", [total]);
        return fastBackendActive && derivedCount > 0
            ? localize("storage.status.legacy_search_cache", [text, derivedCount.ToString("N0")])
            : text;
    }

    private bool IsMaintenanceFastBackendActive()
    {
        var kind = _services.GetService<ISearchBackendStatusProvider>()?.Current.Kind;
        // Do NOT resolve MxiFileIndexStore just to inspect storage; this Settings
        // page must preserve the empty-custom/disabled lazy-indexer contract.
        return kind is SearchBackendKind.Everything or SearchBackendKind.NtfsMftUsn
            || (ReferenceEquals(_services, App.Services) && App.IsMxiIndexStoreInitialized
                && MxiIndexPolicy.IsUnifiedMxiEnabled(_services.GetService<ISettingsService>()));
    }

    private void CancelMaintenanceDatabaseRefresh()
    {
        Interlocked.Increment(ref _maintenanceDatabaseGeneration);
        var previous = Interlocked.Exchange(ref _maintenanceDatabaseCts, null);
        if (previous != null)
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal async Task RefreshMaintenanceDatabaseStatusAsync()
    {
        if (_isUnmounted || !string.Equals(_section, "search", StringComparison.Ordinal)) return;
        // Unit/synthetic view construction must never touch the user's database.
        if (MaintenanceDatabaseInspectionOverride == null && (!IsMounted || !ReferenceEquals(_services, App.Services)))
            return;
        CancelMaintenanceDatabaseRefresh();
        var generation = Volatile.Read(ref _maintenanceDatabaseGeneration);
        var cts = new CancellationTokenSource();
        _maintenanceDatabaseCts = cts;
        var token = cts.Token;
        try
        {
            var fast = IsMaintenanceFastBackendActive();
            var inspector = MaintenanceDatabaseInspectionOverride;
            var result = inspector != null
                ? await inspector(fast, token)
                : await Task.Run(() => fast
                    ? DatabaseSpaceMaintenance.InspectWithCacheCount(RuntimePaths.DatabasePath, token)
                    : (DatabaseSpaceMaintenance.Inspect(RuntimePaths.DatabasePath, token), 0L), token);
            if (token.IsCancellationRequested || generation != Volatile.Read(ref _maintenanceDatabaseGeneration)
                || _isUnmounted || !string.Equals(_section, "search", StringComparison.Ordinal)) return;
            _maintenanceDatabaseStatus = FormatMaintenanceDatabaseStatus(result.Item1, result.Item2, fast, (key, args) => Loc(key, args));
            InvalidateIfMounted();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!token.IsCancellationRequested && generation == Volatile.Read(ref _maintenanceDatabaseGeneration))
            {
                _maintenanceDatabaseStatus = null;
                InvalidateIfMounted();
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _maintenanceDatabaseCts, null, cts);
            cts.Dispose();
        }
    }

    private void DetachMaintenanceDatabaseModal()
    {
        if (_maintenanceDatabaseModal.HasValue)
            AwModalHost.Changed -= OnMaintenanceDatabaseModalChanged;
        _maintenanceDatabaseModal = null;
    }

    private void OnMaintenanceDatabaseModalChanged()
    {
        if (_maintenanceDatabaseModal is not { } id || AwModalHost.Snapshot().Any(entry => entry.Id == id)) return;
        DetachMaintenanceDatabaseModal();
        if (!_isUnmounted && string.Equals(_section, "search", StringComparison.Ordinal))
            _ = RefreshMaintenanceDatabaseStatusAsync();
    }

    private void OpenMaintenanceDatabaseOptimization()
    {
        if (_isUnmounted || OnOpenDatabaseOptimization == null) return;
        var before = AwModalHost.Snapshot().Select(e => e.Id).ToHashSet();
        OnOpenDatabaseOptimization();
        DetachMaintenanceDatabaseModal();
        var opened = AwModalHost.Snapshot().LastOrDefault(e => !before.Contains(e.Id));
        if (opened != null)
        {
            _maintenanceDatabaseModal = opened.Id;
            AwModalHost.Changed += OnMaintenanceDatabaseModalChanged;
        }
    }

    internal Div BuildDatabaseMaintenanceSection()
    {
        var button = GlobalControls.Button(Loc("storage.optimize.button"), OpenMaintenanceDatabaseOptimization,
            "secondary", compact: true, enabled: OnOpenDatabaseOptimization != null);
        button.Attributes["data-role"] = "database-optimize-btn";
        var row = BuildRow(Loc("storage.database"), button, string.IsNullOrEmpty(_maintenanceDatabaseStatus) ? null : _maintenanceDatabaseStatus);
        row.Attributes["data-role"] = "database-storage-row";
        if (_maintenanceDatabaseStatus is { Length: > 0 } text)
            row.Attributes["data-status"] = text;
        return BuildSection(Loc("storage.section"), BuildGroup(row));
    }
}
