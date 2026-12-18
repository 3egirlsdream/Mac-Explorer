using System;
using System.Collections.Concurrent;
using System.IO;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Reference-counted FileSystemWatcher pool implementing IFSEventsWatcher on Windows.
/// </summary>
public sealed class WindowsDirectoryWatcher : IFSEventsWatcher, IDisposable
{
    private sealed class WatchEntry : IDisposable
    {
        public int RefCount;
        public FileSystemWatcher? Watcher;
        public void Dispose() => Watcher?.Dispose();
    }

    private readonly IDirectoryChangeNotifier _notifier;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, WatchEntry> _watches = new(StringComparer.OrdinalIgnoreCase);

    public WindowsDirectoryWatcher(IDirectoryChangeNotifier notifier)
    {
        _notifier = notifier;
    }

    public void WatchDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var normalized = PlatformPath.Normalize(path);
        if (!Directory.Exists(normalized))
            return;

        lock (_gate)
        {
            if (_watches.TryGetValue(normalized, out var existing))
            {
                existing.RefCount++;
                return;
            }

            try
            {
                var watcher = new FileSystemWatcher(normalized)
                {
                    IncludeSubdirectories = false,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                                   NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
                };
                watcher.Created += (_, _) => _notifier.NotifyChanged([normalized]);
                watcher.Deleted += (_, _) => _notifier.NotifyChanged([normalized]);
                watcher.Changed += (_, _) => _notifier.NotifyChanged([normalized]);
                watcher.Renamed += (_, _) => _notifier.NotifyChanged([normalized]);
                watcher.Error += (_, _) => _notifier.NotifyChanged([normalized]);
                watcher.EnableRaisingEvents = true;

                _watches[normalized] = new WatchEntry { RefCount = 1, Watcher = watcher };
            }
            catch
            {
                // Ignore directories that cannot be watched (e.g. disconnected network shares).
            }
        }
    }

    public void UnwatchDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        var normalized = PlatformPath.Normalize(path);
        lock (_gate)
        {
            if (!_watches.TryGetValue(normalized, out var entry))
                return;

            entry.RefCount--;
            if (entry.RefCount <= 0 && _watches.TryRemove(normalized, out var removed))
                removed.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var entry in _watches.Values)
                entry.Dispose();
            _watches.Clear();
        }
    }
}
