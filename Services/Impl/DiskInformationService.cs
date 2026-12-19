using MacExplorer.Models;
using MacExplorer.Platforms.MacOS;

namespace MacExplorer.Services.Impl;

public sealed class DiskInformationService : IDiskInformationService
{
    private readonly SemaphoreSlim _queryLock = new(1);

    public async Task<IReadOnlyList<DiskInfo>> GetLocalDisksAsync(CancellationToken cancellationToken)
    {
        await _queryLock.WaitAsync(cancellationToken);
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                var result = await Task.Run(
                    () => Platforms.Windows.Native.WindowsVolumeSnapshotCache.GetOrScanLocal().LocalDisks,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
#endif
            return await GetMountedDisksCoreAsync(cancellationToken);
        }
        finally { _queryLock.Release(); }
    }

    public async Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken)
    {
        await _queryLock.WaitAsync(cancellationToken);
        try
        {
            return await GetMountedDisksCoreAsync(cancellationToken);
        }
        finally { _queryLock.Release(); }
    }

    private static async Task<IReadOnlyList<DiskInfo>> GetMountedDisksCoreAsync(CancellationToken cancellationToken)
    {
        var result = await Task.Run(() =>
        {
            if (OperatingSystem.IsMacOS())
                return MacDiskNative.GetMountedDisks();
#if WINDOWS
            if (OperatingSystem.IsWindows())
                return Platforms.Windows.Native.WindowsDiskNative.GetMountedDisks();
#endif
            return Array.Empty<DiskInfo>();
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }
}
