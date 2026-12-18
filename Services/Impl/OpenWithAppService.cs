using System.Collections.Concurrent;
using System.Diagnostics;
using MacExplorer.Models;
using MacExplorer.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

public class OpenWithAppService : IOpenWithAppService, IDisposable, IIdleMemoryCache
{
    internal const int DefaultMaxIconCacheEntries = 64;
    internal const long DefaultMaxIconCacheBytes = 2 * 1024 * 1024;

    private sealed record IconCacheEntry(string Key, string Value, long Bytes)
    {
        public DateTime LastUsedUtc = DateTime.UtcNow;
    }

    private readonly DatabaseConnectionFactory _connectionFactory;
    private SqliteConnection? _connectionInstance;
    private bool _loaded;
    private bool _iconBackfillScheduled;
    private bool _disposed;
    private readonly ILogger<OpenWithAppService>? _logger;
    private readonly Func<string, string?> _extractIconByPath;
    private readonly int _maxIconEntries;
    private readonly long _maxIconBytes;
    private List<OpenWithApp> _cache = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly object _iconCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<IconCacheEntry>> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<IconCacheEntry> _iconLru = [];
    private long _iconCacheBytes;
    private readonly ConcurrentDictionary<string, Task<string?>> _iconLoads = new(StringComparer.OrdinalIgnoreCase);

    private Task<List<AppListItem>>? _installedApps;
    private DateTimeOffset _installedAppsExpires;

    public OpenWithAppService(DatabaseConnectionFactory connectionFactory, ILogger<OpenWithAppService>? logger = null)
        : this(connectionFactory, null, DefaultMaxIconCacheEntries, DefaultMaxIconCacheBytes, logger) { }

    internal OpenWithAppService(
        DatabaseConnectionFactory connectionFactory,
        Func<string, string?>? extractIconByPath,
        int maxIconEntries = DefaultMaxIconCacheEntries,
        long maxIconBytes = DefaultMaxIconCacheBytes,
        ILogger<OpenWithAppService>? logger = null)
    {
        _connectionFactory = connectionFactory;
        _extractIconByPath = extractIconByPath ?? ExtractIconBase64;
        _maxIconEntries = Math.Max(1, maxIconEntries);
        _maxIconBytes = Math.Max(1, maxIconBytes);
        _logger = logger;
        MemoryCacheMaintenance.Register(this);
    }

    internal int IconCacheCount
    {
        get { lock (_iconCacheLock) return _iconCache.Count; }
    }

    internal long IconCacheBytes
    {
        get { lock (_iconCacheLock) return _iconCacheBytes; }
    }

    internal void TrimMemory(DateTime unusedBefore)
    {
        lock (_iconCacheLock)
        {
            while (_iconLru.Last is { } last && last.Value.LastUsedUtc < unusedBefore)
                RemoveIconNodeLocked(last);
        }

        lock (_lock)
        {
            if (_installedApps is { IsCompleted: true } && DateTimeOffset.UtcNow >= _installedAppsExpires)
                _installedApps = null;
        }
    }

    void IIdleMemoryCache.TrimMemory(DateTime unusedBefore) => TrimMemory(unusedBefore);

    private bool TryGetCachedIcon(string key, out string? value)
    {
        lock (_iconCacheLock)
        {
            if (!_iconCache.TryGetValue(key, out var node))
            {
                value = null;
                return false;
            }
            node.Value.LastUsedUtc = DateTime.UtcNow;
            if (!ReferenceEquals(_iconLru.First, node))
            {
                _iconLru.Remove(node);
                _iconLru.AddFirst(node);
            }
            value = node.Value.Value;
            return true;
        }
    }

    private void CacheIcon(string key, string value)
    {
        var bytes = ((long)key.Length + value.Length) * sizeof(char);
        if (bytes > _maxIconBytes) return;
        lock (_iconCacheLock)
        {
            if (_iconCache.TryGetValue(key, out var existing))
                RemoveIconNodeLocked(existing);
            var node = _iconLru.AddFirst(new IconCacheEntry(key, value, bytes));
            _iconCache[key] = node;
            _iconCacheBytes += bytes;
            while ((_iconCache.Count > _maxIconEntries || _iconCacheBytes > _maxIconBytes) && _iconLru.Last is { } last)
                RemoveIconNodeLocked(last);
        }
    }

    private void RemoveIconNodeLocked(LinkedListNode<IconCacheEntry> node)
    {
        _iconCache.Remove(node.Value.Key);
        _iconLru.Remove(node);
        _iconCacheBytes -= node.Value.Bytes;
    }

    private SqliteConnection EnsureConnectionLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _connectionInstance ??= _connectionFactory.GetConnection();
    }

    private void LoadAll()
    {
        try
        {
            var connection = EnsureConnectionLocked();
            if (OperatingSystem.IsWindows())
                MigrateWindowsBuiltInEntries(connection);
            var list = ReadAll(connection);
            lock (_lock) { _cache = list; }
            Volatile.Write(ref _loaded, true);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to load open_with_apps in {Method}", nameof(LoadAll));
        }
    }

    private static void MigrateWindowsBuiltInEntries(SqliteConnection connection)
    {
        try
        {
            using var deleteFinder = connection.CreateCommand();
            deleteFinder.CommandText = "DELETE FROM open_with_apps WHERE bundle_id = @bundleId";
            deleteFinder.Parameters.AddWithValue("@bundleId", BuiltInOpenWithActions.RevealInFinderBundleId);
            deleteFinder.ExecuteNonQuery();

            using var updateTerminal = connection.CreateCommand();
            updateTerminal.CommandText = "UPDATE open_with_apps SET label = @newLabel WHERE bundle_id = @bundleId AND label = @oldLabel";
            updateTerminal.Parameters.AddWithValue("@newLabel", BuiltInOpenWithActions.WindowsTerminalLabel);
            updateTerminal.Parameters.AddWithValue("@bundleId", BuiltInOpenWithActions.OpenInTerminalBundleId);
            updateTerminal.Parameters.AddWithValue("@oldLabel", BuiltInOpenWithActions.OpenInTerminalLabel);
            updateTerminal.ExecuteNonQuery();
        }
        catch
        {
            // ReadAll also guards built-in filtering and display labels in memory.
        }
    }

    private async Task EnsureLoadedAsync()
    {
        if (Volatile.Read(ref _loaded) || _disposed)
            return;

        await _connectionLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || Volatile.Read(ref _loaded))
                return;

            LoadAll();
            if (!_iconBackfillScheduled)
            {
                _iconBackfillScheduled = true;
                _ = Task.Run(FillMissingIcons);
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private static List<OpenWithApp> ReadAll(SqliteConnection connection)
    {
        var list = new List<OpenWithApp>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id, bundle_id, label, is_top_level, sort_order, icon_base64 FROM open_with_apps ORDER BY sort_order";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var bundleId = reader.GetString(1);
            if (OperatingSystem.IsWindows() && BuiltInOpenWithActions.IsRevealInFinder(bundleId))
                continue;

            var iconBase64 = reader.IsDBNull(5) ? null : reader.GetString(5);
#if WINDOWS
            if (OperatingSystem.IsWindows() && BuiltInOpenWithActions.IsOpenInTerminal(bundleId) && string.IsNullOrEmpty(iconBase64))
                iconBase64 = Platforms.Windows.Native.WindowsShellNative.TryExtractWindowsTerminalIconBase64(64);
#endif
            list.Add(new OpenWithApp
            {
                Id = reader.GetInt32(0),
                BundleId = bundleId,
                Label = reader.GetString(2),
                IsTopLevel = reader.GetInt32(3) != 0,
                SortOrder = reader.GetInt32(4),
                IconBase64 = iconBase64,
            });
        }
        return list;
    }

    private void FillMissingIcons()
    {
        if (_disposed) return;
        List<OpenWithApp> needsIcon;
        lock (_lock) { needsIcon = _cache.Where(a => a.IconBase64 == null).ToList(); }

        if (needsIcon.Count == 0) return;

        var resolved = new List<(long Id, string Icon)>(needsIcon.Count);
        foreach (var app in needsIcon)
        {
            if (_disposed) return;
            try
            {
                var icon = BuiltInOpenWithActions.IsBuiltIn(app.BundleId)
                    ? ReadBuiltInIconBase64(app.BundleId)
                    : ReadAppIconBase64(app.BundleId);
                if (icon != null)
                    resolved.Add((app.Id, icon));
            }
            catch { }
        }

        if (resolved.Count == 0 || _disposed) return;

        _connectionLock.Wait();
        try
        {
            if (_disposed) return;
            var connection = EnsureConnectionLocked();
            foreach (var (id, icon) in resolved)
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "UPDATE open_with_apps SET icon_base64 = @icon WHERE id = @id AND icon_base64 IS NULL";
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@icon", icon);
                cmd.ExecuteNonQuery();
            }

            var refreshed = ReadAll(connection);
            lock (_lock) { _cache = refreshed; }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to refresh open_with_apps cache after icon fill");
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<List<OpenWithApp>> GetAllAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        lock (_lock) { return new List<OpenWithApp>(_cache); }
    }

    public async Task<List<OpenWithApp>> GetTopLevelAppsAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        lock (_lock) { return _cache.Where(a => a.IsTopLevel).ToList(); }
    }

    public async Task<List<OpenWithApp>> GetSubmenuAppsAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        lock (_lock) { return _cache.Where(a => !a.IsTopLevel).ToList(); }
    }

    public Task<string?> GetAppIconBase64Async(string bundleId)
    {
        if (BuiltInOpenWithActions.IsRevealInFinder(bundleId))
            return OperatingSystem.IsWindows()
                ? Task.FromResult<string?>(null)
                : GetAppIconBase64ByPathAsync(BuiltInOpenWithActions.FinderAppPath);
        if (BuiltInOpenWithActions.IsOpenInTerminal(bundleId))
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                if (TryGetCachedIcon(bundleId, out var cachedWinTerm))
                    return Task.FromResult(cachedWinTerm);
                return _iconLoads.GetOrAdd(bundleId, id => Task.Run<string?>(() =>
                {
                    try
                    {
                        var icon = ReadBuiltInIconBase64(id);
                        if (!string.IsNullOrEmpty(icon)) CacheIcon(id, icon);
                        return icon;
                    }
                    finally { _iconLoads.TryRemove(id, out _); }
                }));
            }
#endif
            return GetAppIconBase64Async(BuiltInOpenWithActions.TerminalBundleId);
        }

        if (TryGetCachedIcon(bundleId, out var cachedIcon))
            return Task.FromResult(cachedIcon);

        return _iconLoads.GetOrAdd(bundleId, id => Task.Run<string?>(() =>
        {
            try
            {
                var icon = ReadAppIconBase64(id);
                if (!string.IsNullOrEmpty(icon))
                    CacheIcon(id, icon);
                return icon;
            }
            finally
            {
                _iconLoads.TryRemove(id, out _);
            }
        }));
    }

    public Task<string?> GetAppIconBase64ByPathAsync(string appPath)
    {
        if (string.IsNullOrWhiteSpace(appPath))
            return Task.FromResult<string?>(null);

        var cacheKey = $"path:{appPath}";
        if (TryGetCachedIcon(cacheKey, out var cachedIcon))
            return Task.FromResult(cachedIcon);

        return _iconLoads.GetOrAdd(cacheKey, key => Task.Run<string?>(() =>
        {
            try
            {
                var icon = _extractIconByPath(appPath);
                if (!string.IsNullOrEmpty(icon))
                    CacheIcon(key, icon);
                return icon;
            }
            finally
            {
                _iconLoads.TryRemove(key, out _);
            }
        }));
    }

    public async Task AddAsync(string bundleId, string label, bool isTopLevel, string? iconBase64 = null)
    {
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            int maxOrder;
            lock (_lock) { maxOrder = _cache.Count > 0 ? _cache.Max(a => a.SortOrder) + 1 : 0; }

            await _connectionLock.WaitAsync();
            try
            {
                using var cmd = EnsureConnectionLocked().CreateCommand();
                cmd.CommandText = """
                    INSERT INTO open_with_apps (bundle_id, label, is_top_level, sort_order, icon_base64)
                    VALUES (@bundleId, @label, @isTopLevel, @sortOrder, @iconBase64)
                    """;
                cmd.Parameters.AddWithValue("@bundleId", bundleId);
                cmd.Parameters.AddWithValue("@label", label);
                cmd.Parameters.AddWithValue("@isTopLevel", isTopLevel ? 1 : 0);
                cmd.Parameters.AddWithValue("@sortOrder", maxOrder);
                cmd.Parameters.AddWithValue("@iconBase64", (object?)iconBase64 ?? DBNull.Value);
                await cmd.ExecuteNonQueryAsync();

                LoadAll(); // Refresh cache
            }
            finally
            {
                _connectionLock.Release();
            }

            if (string.IsNullOrWhiteSpace(iconBase64))
                _ = Task.Run(FillMissingIcons);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to add open_with_app {BundleId}", bundleId);
        }
    }

    public async Task UpdateAsync(int id, string? label, bool? isTopLevel, int? sortOrder)
    {
        try
        {
            await EnsureLoadedAsync().ConfigureAwait(false);
            OpenWithApp? existing;
            lock (_lock) { existing = _cache.FirstOrDefault(a => a.Id == id); }
            if (existing == null) return;

            var newLabel = label ?? existing.Label;
            var newIsTopLevel = isTopLevel ?? existing.IsTopLevel;
            var newSortOrder = sortOrder ?? existing.SortOrder;

            await _connectionLock.WaitAsync();
            try
            {
                using var cmd = EnsureConnectionLocked().CreateCommand();
                cmd.CommandText = """
                    UPDATE open_with_apps SET label = @label, is_top_level = @isTopLevel, sort_order = @sortOrder WHERE id = @id
                    """;
                cmd.Parameters.AddWithValue("@id", id);
                cmd.Parameters.AddWithValue("@label", newLabel);
                cmd.Parameters.AddWithValue("@isTopLevel", newIsTopLevel ? 1 : 0);
                cmd.Parameters.AddWithValue("@sortOrder", newSortOrder);
                await cmd.ExecuteNonQueryAsync();

                LoadAll();
            }
            finally
            {
                _connectionLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to update open_with_app {Id}", id);
        }
    }

    public async Task RemoveAsync(int id)
    {
        try
        {
            await _connectionLock.WaitAsync();
            try
            {
                using var cmd = EnsureConnectionLocked().CreateCommand();
                cmd.CommandText = "DELETE FROM open_with_apps WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                await cmd.ExecuteNonQueryAsync();

                LoadAll();
            }
            finally
            {
                _connectionLock.Release();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to remove open_with_app {Id}", id);
        }
    }

    public async Task<int> RemoveUnavailableAppsAsync()
    {
        await EnsureLoadedAsync().ConfigureAwait(false);
        List<OpenWithApp> configuredApps;
        lock (_lock) { configuredApps = new List<OpenWithApp>(_cache); }

        var unavailableIds = await Task.Run(() => configuredApps
            .Where(app => !BuiltInOpenWithActions.IsBuiltIn(app.BundleId)
                && GetApplicationAvailability(app.BundleId) == ApplicationAvailability.NotInstalled)
            .Select(app => app.Id)
            .ToList());
        if (unavailableIds.Count == 0)
            return 0;

        await _connectionLock.WaitAsync();
        try
        {
            var connection = EnsureConnectionLocked();
            using var transaction = connection.BeginTransaction();
            foreach (var id in unavailableIds)
            {
                using var cmd = connection.CreateCommand();
                cmd.Transaction = transaction;
                cmd.CommandText = "DELETE FROM open_with_apps WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", id);
                await cmd.ExecuteNonQueryAsync();
            }
            transaction.Commit();
            LoadAll();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to remove unavailable open-with applications");
            return 0;
        }
        finally
        {
            _connectionLock.Release();
        }

        return unavailableIds.Count;
    }

    public async Task<List<AppListItem>> GetInstalledAppsAsync()
    {
        Task<List<AppListItem>> pending;
        lock (_lock)
        {
            if (_installedApps == null || _installedApps.IsFaulted
                || (_installedApps.IsCompleted && DateTimeOffset.UtcNow >= _installedAppsExpires))
            {
                _installedAppsExpires = DateTimeOffset.UtcNow.AddMinutes(1);
#if WINDOWS
                _installedApps = Task.Run(DiscoverWindowsInstalledApps);
#else
                _installedApps = Task.Run(() => DiscoverInstalledApps([
                    "/Applications", "/System/Applications",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications")
                ]));
#endif
            }
            pending = _installedApps;
        }
        return new List<AppListItem>(await pending);
    }

    internal static List<AppListItem> DiscoverInstalledApps(IEnumerable<string> roots)
    {
        var apps = new List<AppListItem>();
        var directories = new Stack<string>(roots);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (directories.TryPop(out var directory))
        {
            if (!visited.Add(directory) || !Directory.Exists(directory)) continue;
            try
            {
                if (directory.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    var plist = Path.Combine(directory, "Contents", "Info.plist");
                    if (!File.Exists(plist)) continue;
                    var bundleId = ReadPlistValue(plist, "CFBundleIdentifier");
                    if (string.IsNullOrEmpty(bundleId)) continue;
                    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    {
                        Path.GetFileNameWithoutExtension(directory)
                    };
                    foreach (var key in new[] { "CFBundleName", "CFBundleDisplayName" })
                        if (ReadPlistValue(plist, key) is { } name) names.Add(name);
                    var resources = Path.Combine(directory, "Contents", "Resources");
                    if (Directory.Exists(resources))
                    {
                        foreach (var locale in Directory.EnumerateDirectories(resources, "*.lproj"))
                        {
                            var strings = Path.Combine(locale, "InfoPlist.strings");
                            if (!File.Exists(strings)) continue;
                            foreach (var key in new[] { "CFBundleName", "CFBundleDisplayName" })
                                if (ReadPlistValue(strings, key) is { } name) names.Add(name);
                        }
                    }
                    apps.Add(new AppListItem
                    {
                        Name = ReadPlistValue(plist, "CFBundleDisplayName")
                            ?? ReadPlistValue(plist, "CFBundleName") ?? Path.GetFileNameWithoutExtension(directory),
                        Names = names.ToArray(), BundleId = bundleId, AppPath = directory
                    });
                    continue;
                }
                foreach (var child in Directory.EnumerateDirectories(directory))
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        directories.Push(child);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An inaccessible application must not hide other installed applications.
            }
        }
        return apps.DistinctBy(app => app.BundleId, StringComparer.OrdinalIgnoreCase)
            .OrderBy(app => app.Name).ToList();
    }

    private static ApplicationAvailability GetApplicationAvailability(string bundleId)
    {
#if WINDOWS
        return Platforms.Windows.Services.WindowsContextMenuService.ResolveExecutablePath(bundleId) != null
            ? ApplicationAvailability.Installed
            : ApplicationAvailability.NotInstalled;
#else
        if (DistributionChannel.IsAppStore)
            return Platforms.MacOS.MacSandboxNative.ApplicationPath(bundleId) == null
                ? ApplicationAvailability.NotInstalled : ApplicationAvailability.Installed;

        try
        {
            var script = $"""
                ObjC.import('AppKit');
                var url = $.NSWorkspace.sharedWorkspace.URLForApplicationWithBundleIdentifier('{EscapeJavaScript(bundleId)}');
                url ? ObjC.unwrap(url.path) : '';
                """;
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/osascript",
                ArgumentList = { "-l", "JavaScript", "-e", script },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process == null)
                return ApplicationAvailability.Unknown;

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(3000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return ApplicationAvailability.Unknown;
            }

            _ = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                return ApplicationAvailability.Unknown;

            var appPath = outputTask.GetAwaiter().GetResult().Trim();
            return !string.IsNullOrEmpty(appPath) && Directory.Exists(appPath)
                ? ApplicationAvailability.Installed
                : ApplicationAvailability.NotInstalled;
        }
        catch
        {
            return ApplicationAvailability.Unknown;
        }
#endif
    }

    private static string EscapeJavaScript(string value) =>
        value.Replace("\\", "\\\\").Replace("'", "\\'");

    private enum ApplicationAvailability
    {
        Unknown,
        Installed,
        NotInstalled
    }

    private static string? ExtractIconBase64(string appPath)
    {
#if WINDOWS
        return Platforms.Windows.Native.WindowsShellNative.TryExtractIconBase64(appPath, 64);
#else
        return Platforms.MacOS.MacSandboxNative.ApplicationIcon(appPath, 64);
#endif
    }

    private string? ReadBuiltInIconBase64(string bundleId)
    {
#if WINDOWS
        if (BuiltInOpenWithActions.IsRevealInFinder(bundleId))
            return null;
        return Platforms.Windows.Native.WindowsShellNative.TryExtractWindowsTerminalIconBase64(64);
#else
        return BuiltInOpenWithActions.IsRevealInFinder(bundleId)
            ? ExtractIconBase64(BuiltInOpenWithActions.FinderAppPath)
            : ReadAppIconBase64(BuiltInOpenWithActions.TerminalBundleId);
#endif
    }

    private string? ReadAppIconBase64(string bundleId)
    {
#if WINDOWS
        var exe = Platforms.Windows.Services.WindowsContextMenuService.ResolveExecutablePath(bundleId);
        return exe == null ? null : ExtractIconBase64(exe);
#else
        if (DistributionChannel.IsAppStore)
        {
            var application = Platforms.MacOS.MacSandboxNative.ApplicationPath(bundleId);
            return application == null ? null : ExtractIconBase64(application);
        }
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "/usr/bin/mdfind",
                ArgumentList = { $"kMDItemCFBundleIdentifier == '{bundleId}'" },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            if (process != null)
            {
                if (!process.WaitForExit(1500))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    return null;
                }

                var appPath = process.StandardOutput.ReadToEnd()
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault(path => path.EndsWith(".app", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(appPath))
                    return ExtractIconBase64(appPath);
            }
        }
        catch { }

        // Fallback for systems where Spotlight indexing is unavailable.
        var searchPaths = new[] { "/Applications", "/System/Applications", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications") };
        foreach (var searchPath in searchPaths)
        {
            try
            {
                if (!Directory.Exists(searchPath)) continue;
                foreach (var dir in Directory.EnumerateDirectories(searchPath, "*.app", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var plistPath = Path.Combine(dir, "Contents", "Info.plist");
                        if (!File.Exists(plistPath)) continue;
                        var bundleId2 = ReadPlistValue(plistPath, "CFBundleIdentifier");
                        if (string.IsNullOrEmpty(bundleId2)) continue;
                        if (bundleId2 == bundleId)
                        {
                            var icon = ExtractIconBase64(dir);
                            System.Diagnostics.Debug.WriteLine($"[ReadAppIconBase64] {bundleId} -> {dir} -> icon: {(icon != null ? $"{icon.Length} chars" : "NULL")}");
                            return icon;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }
        System.Diagnostics.Debug.WriteLine($"[ReadAppIconBase64] {bundleId} -> NOT FOUND");
        return null;
#endif
    }

#if WINDOWS
    private static List<AppListItem> DiscoverWindowsInstalledApps()
    {
        var apps = new List<AppListItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            try
            {
                using var appPaths = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths");
                if (appPaths == null) continue;
                foreach (var subKeyName in appPaths.GetSubKeyNames())
                {
                    try
                    {
                        using var sub = appPaths.OpenSubKey(subKeyName);
                        var rawPath = sub?.GetValue(null) as string;
                        if (string.IsNullOrWhiteSpace(rawPath)) continue;
                        var exePath = Environment.ExpandEnvironmentVariables(rawPath.Trim().Trim('"'));
                        if (!File.Exists(exePath) || !seen.Add(exePath)) continue;

                        var displayName = Path.GetFileNameWithoutExtension(exePath);
                        try
                        {
                            var info = FileVersionInfo.GetVersionInfo(exePath);
                            if (!string.IsNullOrWhiteSpace(info.FileDescription))
                                displayName = info.FileDescription.Trim();
                            else if (!string.IsNullOrWhiteSpace(info.ProductName))
                                displayName = info.ProductName.Trim();
                        }
                        catch { }

                        apps.Add(new AppListItem
                        {
                            Name = displayName,
                            Names = [displayName, Path.GetFileNameWithoutExtension(exePath)],
                            BundleId = exePath,
                            AppPath = exePath
                        });
                    }
                    catch { }
                }
            }
            catch { }
        }

        return apps.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
#endif

    public void Dispose()
    {
        if (_disposed) return;
        lock (_iconCacheLock)
        {
            _iconCache.Clear();
            _iconLru.Clear();
            _iconCacheBytes = 0;
        }
        lock (_lock) { _installedApps = null; }
        var acquired = _connectionLock.Wait(TimeSpan.FromSeconds(2));
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (acquired)
            {
                _connectionInstance?.Close();
                _connectionInstance?.Dispose();
                _connectionInstance = null;
            }
        }
        finally
        {
            if (acquired) _connectionLock.Release();
        }
    }

    private static string? ReadPlistValue(string plistPath, string key)
    {
        var value = Platforms.MacOS.MacSandboxNative.ReadPlistValue(plistPath, key);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

}
