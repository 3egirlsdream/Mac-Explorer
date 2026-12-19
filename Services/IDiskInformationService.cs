using MacExplorer.Models;

namespace MacExplorer.Services;

public interface IDiskInformationService
{
    Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken);

    /// <summary>Fast local-only disk snapshot used on startup so sleeping network drives never block Home storage cards.</summary>
    Task<IReadOnlyList<DiskInfo>> GetLocalDisksAsync(CancellationToken cancellationToken)
        => GetMountedDisksAsync(cancellationToken);
}
