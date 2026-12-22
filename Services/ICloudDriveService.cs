using MacExplorer.Models;

namespace MacExplorer.Services;

public enum CloudItemState
{
    Local,
    CloudOnly,
    Downloading,
    Error,
    Unavailable
}

public enum CloudFileAction
{
    Open,
    OpenWith,
    ArchiveBrowse,
    QuickLook,
    Preview,
    Edit,
    Compress,
    Copy,
    CrossVolumeMove,
    SameVolumeMove,
    Delete,
    CutMark,
    Rename
}

/// <summary>
/// Platform abstraction for iCloud Drive cloud-only (dataless) files.
/// Implemented on macOS only; Windows uses <see cref="Impl.NoOpCloudDriveService"/>.
/// </summary>
public interface ICloudDriveService
{
    bool IsSupported { get; }
    string? ICloudDrivePath { get; }

    bool IsInICloudDrive(string path);
    bool IsCloudOnly(string path);
    bool IsDownloading(string path);
    bool ShouldBlockAction(FileSystemEntry entry, CloudFileAction action);

    /// <summary>
    /// Ensures a cloud-only file is downloaded locally. Deduplicates concurrent requests
    /// and invokes <paramref name="onReady"/> only after the file becomes local and the
    /// waiting background task has not been cancelled.
    /// </summary>
    Task<bool> EnsureDownloadedAsync(string path, Func<Task>? onReady = null, CancellationToken ct = default);

    /// <summary>
    /// Evicts a local copy of an iCloud Drive file, turning it back into a cloud-only placeholder.
    /// </summary>
    Task EvictAsync(string path, CancellationToken ct = default);

    event Action<string, CloudItemState>? ItemStateChanged;
}
