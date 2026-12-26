using MacExplorer.Platforms.Abstractions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.Logging;
using Avalonia.Threading;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Singleton change router. Collects affected directory paths, debounces 200ms,
/// then dispatches RefreshFromNotification to all registered ViewModels whose
/// CurrentPath matches a changed directory.
/// </summary>
public class DirectoryChangeNotifier : IDirectoryChangeNotifier, IDisposable
{
    private const int SuppressionSweepThreshold = 64;
    private const int StormTrimThreshold = 256;

    private readonly ILogger<DirectoryChangeNotifier>? _logger;
    private readonly object _lock = new();
    private readonly List<WeakReference<FileListViewModel>> _viewModels = new();
    private readonly Dictionary<string, HashSet<FileListViewModel>> _expanded = new(PlatformPath.Comparer);
    private HashSet<string> _pendingChanges = new(PlatformPath.Comparer);
    private Dictionary<string, HashSet<FileListViewModel>> _excludedVms = new(PlatformPath.Comparer);
    private readonly Dictionary<string, DateTimeOffset> _suppressedRefreshUntil = new(PlatformPath.Comparer);
    private HashSet<string> _debounceDirs = new(PlatformPath.Comparer);
    private Dictionary<string, HashSet<FileListViewModel>> _debounceExcluded = new(PlatformPath.Comparer);
    private Timer? _debounceTimer;
    private volatile bool _disposed;
    public event Action<IReadOnlyList<string>>? DirectoriesChanged;

    public DirectoryChangeNotifier(
        ILogger<DirectoryChangeNotifier>? logger = null)
    {
        _logger = logger;
    }

    public void Subscribe(FileListViewModel vm)
    {
        lock (_lock)
        {
            if (_disposed) return;
            // Clean up dead references
            _viewModels.RemoveAll(wr => !wr.TryGetTarget(out _));
            if (!_viewModels.Any(wr => wr.TryGetTarget(out var existing) && ReferenceEquals(existing, vm)))
                _viewModels.Add(new WeakReference<FileListViewModel>(vm));
        }
    }

    public void Unsubscribe(FileListViewModel vm)
    {
        lock (_lock)
        {
            _viewModels.RemoveAll(wr => !wr.TryGetTarget(out var t) || ReferenceEquals(t, vm));
            RemoveVmFromDirectoryMap(_excludedVms, vm);
            RemoveVmFromDirectoryMap(_expanded, vm);
        }
    }

    public void RegisterExpandedDirectory(FileListViewModel vm, string path)
    {
        path = NormalizeDirectoryPath(path);
        lock (_lock)
        {
            if (_disposed) return;
            if (!_expanded.TryGetValue(path, out var subscribers))
                _expanded[path] = subscribers = new HashSet<FileListViewModel>(ReferenceEqualityComparer.Instance);
            subscribers.Add(vm);
        }
    }

    public void UnregisterExpandedDirectory(FileListViewModel vm, string path)
    {
        path = NormalizeDirectoryPath(path);
        lock (_lock)
        {
            if (!_expanded.TryGetValue(path, out var subscribers)) return;
            subscribers.Remove(vm);
            if (subscribers.Count == 0) _expanded.Remove(path);
        }
    }

    public bool IsExpandedDirectoryWatched(string path)
    {
        lock (_lock) return _expanded.ContainsKey(NormalizeDirectoryPath(path));
    }

    public IReadOnlyList<string> GetExpandedDirectoriesUnder(string path)
    {
        var normalized = NormalizeDirectoryPath(path);
        var prefix = VirtualPath.IsRemotePath(normalized)
            ? normalized.TrimEnd('/') + '/'
            : PlatformPath.EnsureTrailingSeparator(normalized);
        lock (_lock)
            return _expanded.Keys.Where(candidate => candidate.StartsWith(prefix, PlatformPath.Comparison)).ToArray();
    }

    public void NotifyChanged(string[] directoryPaths, FileListViewModel? excludeVm = null)
    {
        if (_disposed || directoryPaths.Length == 0) return;

        var normalizedPaths = NormalizeDistinctPaths(directoryPaths);
        if (normalizedPaths.Length == 0) return;

        DirectoriesChanged?.Invoke(normalizedPaths);

        lock (_lock)
        {
            if (_disposed) return;
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < normalizedPaths.Length; i++)
            {
                var dir = normalizedPaths[i];
                if (_suppressedRefreshUntil.TryGetValue(dir, out var suppressedUntil))
                {
                    if (suppressedUntil > now)
                        continue;

                    _suppressedRefreshUntil.Remove(dir);
                }

                _pendingChanges.Add(dir);
                if (excludeVm != null)
                {
                    if (!_excludedVms.TryGetValue(dir, out var excluded))
                        _excludedVms[dir] = excluded = new HashSet<FileListViewModel>(ReferenceEqualityComparer.Instance);
                    excluded.Add(excludeVm);
                }
            }

            if (_pendingChanges.Count == 0)
                return;

            // Reuse a single kernel Timer under file event storms instead of allocating one per event.
            if (_debounceTimer == null)
                _debounceTimer = new Timer(OnDebounceElapsed, null, 200, Timeout.Infinite);
            else
                _debounceTimer.Change(200, Timeout.Infinite);
        }
    }

    public void SuppressRefresh(string[] directoryPaths, TimeSpan duration)
    {
        if (_disposed || directoryPaths.Length == 0 || duration <= TimeSpan.Zero) return;

        var normalizedPaths = NormalizeDistinctPaths(directoryPaths);
        if (normalizedPaths.Length == 0) return;

        var now = DateTimeOffset.UtcNow;
        var until = now.Add(duration);
        lock (_lock)
        {
            if (_disposed) return;
            if (_suppressedRefreshUntil.Count >= SuppressionSweepThreshold)
                SweepExpiredSuppressionsLocked(now);
            for (var i = 0; i < normalizedPaths.Length; i++)
                _suppressedRefreshUntil[normalizedPaths[i]] = until;
        }
    }

    private void SweepExpiredSuppressionsLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var (path, expiry) in _suppressedRefreshUntil)
        {
            if (expiry <= now)
                (expired ??= []).Add(path);
        }
        if (expired == null) return;
        foreach (var path in expired)
            _suppressedRefreshUntil.Remove(path);
        if (_suppressedRefreshUntil.Count == 0)
            _suppressedRefreshUntil.TrimExcess();
    }

    private static void RemoveVmFromDirectoryMap(Dictionary<string, HashSet<FileListViewModel>> map, FileListViewModel vm)
    {
        List<string>? emptyKeys = null;
        foreach (var (path, subscribers) in map)
        {
            if (subscribers.Remove(vm) && subscribers.Count == 0)
                (emptyKeys ??= []).Add(path);
        }
        if (emptyKeys == null) return;
        foreach (var path in emptyKeys)
            map.Remove(path);
    }

    private static string[] NormalizeDistinctPaths(string[] directoryPaths)
    {
        if (directoryPaths.Length == 1)
        {
            var single = directoryPaths[0];
            return string.IsNullOrWhiteSpace(single) ? [] : [NormalizeDirectoryPath(single)];
        }

        List<string>? list = null;
        HashSet<string>? seen = null;
        for (var i = 0; i < directoryPaths.Length; i++)
        {
            var raw = directoryPaths[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var normalized = NormalizeDirectoryPath(raw);
            if (seen == null)
            {
                if (list == null)
                {
                    list = new List<string>(directoryPaths.Length) { normalized };
                    continue;
                }
                if (list.Count == 1 && string.Equals(list[0], normalized, PlatformPath.Comparison))
                    continue;
                seen = new HashSet<string>(list, PlatformPath.Comparer);
            }
            if (seen.Add(normalized))
                list!.Add(normalized);
        }
        return list == null ? [] : list.ToArray();
    }

    private void OnDebounceElapsed(object? state)
    {
        List<(FileListViewModel Vm, string Path)> targets = new();

        lock (_lock)
        {
            if (_disposed || _pendingChanges.Count == 0) return;
            // Swap with reusable scratch buffers and clear pending queues.
            var pendingCount = _pendingChanges.Count;
            var excludedCount = _excludedVms.Count;
            (_pendingChanges, _debounceDirs) = (_debounceDirs, _pendingChanges);
            (_excludedVms, _debounceExcluded) = (_debounceExcluded, _excludedVms);

            // Find matching VMs
            for (int i = _viewModels.Count - 1; i >= 0; i--)
            {
                if (!_viewModels[i].TryGetTarget(out var vm))
                {
                    _viewModels.RemoveAt(i);
                    continue;
                }

                if (vm.IsHomePage) continue;
                if (string.IsNullOrEmpty(vm.CurrentPath)) continue;
                var currentPath = NormalizeDirectoryPath(vm.CurrentPath);
                var archiveRoot = vm.IsArchiveView && vm.CurrentArchivePath is { } archive
                    ? ArchivePathHelper.Build(archive, "")
                    : null;
                var matchesCurrent = _debounceDirs.Contains(currentPath) && !IsExcludedLocked(currentPath, vm);
                var matchesArchive = archiveRoot != null && _debounceDirs.Contains(archiveRoot) && !IsExcludedLocked(archiveRoot, vm);
                if (matchesCurrent || matchesArchive)
                {
                    // Root refresh reloads open branches; avoid submitting those paths twice.
                    targets.Add((vm, currentPath));
                    continue;
                }
                foreach (var path in _debounceDirs)
                    if (_expanded.TryGetValue(path, out var subscribers) && subscribers.Contains(vm))
                        targets.Add((vm, path));
            }
            _debounceDirs.Clear();
            if (pendingCount > StormTrimThreshold)
                _debounceDirs.TrimExcess();
            foreach (var set in _debounceExcluded.Values)
                set.Clear();
            _debounceExcluded.Clear();
            if (excludedCount > StormTrimThreshold)
                _debounceExcluded.TrimExcess();
        }

        if (targets.Count == 0) return;

        Dispatcher.UIThread.Post(async () =>
        {
            foreach (var (vm, path) in targets)
            {
                try
                {
                    if (string.Equals(path, NormalizeDirectoryPath(vm.CurrentPath), PlatformPath.Comparison))
                        await vm.RefreshFromNotification();
                    else
                        await vm.RefreshExpandedDirectoryFromNotificationAsync(path);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[MacExplorer] DirectoryChangeNotifier refresh failed: {ex.Message}");
                }
            }
        });
    }

    private bool IsExcludedLocked(string path, FileListViewModel vm)
        => _debounceExcluded.TryGetValue(path, out var excluded) && excluded.Contains(vm);

    private static string NormalizeDirectoryPath(string path)
    {
        if (VirtualPath.IsRemotePath(path))
        {
            var (serverId, remotePath) = VirtualPath.ParseRemotePath(path);
            var normalizedRemotePath = remotePath == "/"
                ? "/"
                : remotePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (normalizedRemotePath.Length == 0) normalizedRemotePath = "/";
            return VirtualPath.BuildRemotePath(serverId, normalizedRemotePath);
        }

        if (ArchivePathHelper.IsArchivePath(path))
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return PlatformPath.Normalize(path);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _viewModels.Clear();
            _expanded.Clear();
            _suppressedRefreshUntil.Clear();
            _pendingChanges.Clear();
            _excludedVms.Clear();
            _debounceDirs.Clear();
            _debounceExcluded.Clear();
            DirectoriesChanged = null;
        }
    }
}
