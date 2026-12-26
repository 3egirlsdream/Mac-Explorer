using MacExplorer.Services.Impl;

namespace MacExplorer.Services;

public enum FolderSizeState
{
    None = 0,
    Cached = 1,
    Stale = 2,
    Incomplete = 3,
    Pending = 4,
    Error = 5
}

public enum FolderSizeSource
{
    Walk = 0,
    Everything = 1,
    Mft = 2
}

public readonly record struct FolderSizeSnapshot(
    long? Bytes,
    int FileCount,
    int DirCount,
    bool IsComplete,
    FolderSizeState State,
    FolderSizeSource Source,
    DateTimeOffset? ComputedAt,
    int PendingChanges)
{
    public static readonly FolderSizeSnapshot Empty = new(null, 0, 0, false, FolderSizeState.None, FolderSizeSource.Walk, null, 0);
}

public readonly record struct FolderSizeRuntimeStats(
    bool IsEnabled,
    int CachedCount,
    int QueuedCount,
    string? ActivePath,
    int DirtyCount);

public interface IFolderSizeService
{
    bool IsEnabled { get; }
    event Action<IReadOnlyList<string>>? SizesUpdated;
    event Action? StateChanged;

    FolderSizeSnapshot GetCached(string path);
    void HydrateCache(IReadOnlyList<string> folderPaths);
    void RequestVisible(string parentDirectory, IReadOnlyList<string> childFolderPaths);
    Task RequestViewportAsync(object owner, string parent, IReadOnlyList<string> paths, CancellationToken ct)
        => Task.Run(() => RequestVisible(parent, paths), ct);
    void ReleaseViewport(object owner) { }
    Task<DirectorySizeResult> CalculateImmediateAsync(string path, CancellationToken ct = default);
    void NotifyPathsChanged(IReadOnlyList<string> changedPaths);
    void NotifyForegroundActivity();
    void RecalculateDirectory(string path);
    void ClearCache();
    void ReloadSettings();
    FolderSizeRuntimeStats GetStats();
}
