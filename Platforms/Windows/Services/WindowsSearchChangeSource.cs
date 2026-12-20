using System;
using System.IO;
using System.Threading;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services.Search;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// FileSystemWatcher-backed search change source for Windows (upgraded to ReadDirectoryChangesExW/USN in M2).
/// </summary>
public sealed class WindowsSearchChangeSource : ISearchChangeSource
{
    private long _nextEventId = 1;

    public IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows)
    {
        var normalized = PlatformPath.Normalize(root);
        if (string.IsNullOrWhiteSpace(normalized) || !Directory.Exists(normalized))
            return NoOpDisposable.Instance;

        try
        {
            var watcher = new FileSystemWatcher(normalized)
            {
                IncludeSubdirectories = true,
                InternalBufferSize = 512 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
            };

            void Emit(string? fullPath, SearchChangeKind kind, bool mustRescan = false)
            {
                if (string.IsNullOrWhiteSpace(fullPath))
                    return;
                var isDir = Directory.Exists(fullPath);
                var id = (ulong)Interlocked.Increment(ref _nextEventId);
                onChange(new SearchChange(fullPath, isDir, mustRescan, id, Kind: kind));
            }

            watcher.Created += (_, e) => Emit(e.FullPath, SearchChangeKind.Created);
            watcher.Deleted += (_, e) => Emit(e.FullPath, SearchChangeKind.Removed);
            watcher.Changed += (_, e) => Emit(e.FullPath, SearchChangeKind.Modified);
            watcher.Renamed += (_, e) =>
            {
                Emit(e.OldFullPath, SearchChangeKind.Removed);
                Emit(e.FullPath, SearchChangeKind.Renamed);
            };
            watcher.Error += (_, _) =>
            {
                var id = (ulong)Interlocked.Increment(ref _nextEventId);
                onChange(new SearchChange(normalized, IsDirectory: true, MustRescan: true, EventId: id, RestartWatcher: true));
            };
            watcher.EnableRaisingEvents = true;
            // FileSystemWatcher cannot replay changes from while the app was closed; require a quick reconcile scan on fresh start.
            return new WatchHandle(watcher, initialEventId: (ulong)Interlocked.Read(ref _nextEventId), requiresFullScan: sinceEventId == 0 || !fullScanFollows);
        }
        catch
        {
            return NoOpDisposable.Instance;
        }
    }

    private sealed class WatchHandle(FileSystemWatcher watcher, ulong initialEventId, bool requiresFullScan) : ISearchWatchHandle
    {
        public ulong InitialEventId { get; } = initialEventId;
        public bool RequiresFullScan { get; } = requiresFullScan;
        public bool SupportsDeferredReconciliation => true;
        public void Dispose() => watcher.Dispose();
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}
