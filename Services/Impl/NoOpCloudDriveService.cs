using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

public sealed class NoOpCloudDriveService : ICloudDriveService
{
    public static NoOpCloudDriveService Instance { get; } = new();

    public bool IsSupported => false;
    public string? ICloudDrivePath => null;

    public bool IsInICloudDrive(string path) => false;
    public bool IsCloudOnly(string path) => false;
    public bool IsDownloading(string path) => false;
    public bool ShouldBlockAction(FileSystemEntry entry, CloudFileAction action) => false;

    public Task<bool> EnsureDownloadedAsync(string path, Func<Task>? onReady = null, CancellationToken ct = default)
        => Task.FromResult(true);

    public Task EvictAsync(string path, CancellationToken ct = default) => Task.CompletedTask;

    public event Action<string, CloudItemState>? ItemStateChanged
    {
        add { }
        remove { }
    }
}
