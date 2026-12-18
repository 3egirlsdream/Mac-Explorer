using MacExplorer.Models;

namespace MacExplorer.Services;

public interface IVolumeMonitorService : IDisposable
{
    /// <summary>Additional local fixed volumes beyond the primary system root (e.g. Windows D:, E:).</summary>
    IReadOnlyList<VolumeInfo> LocalVolumes => [];

    /// <summary>Currently mounted external volumes.</summary>
    IReadOnlyList<VolumeInfo> ExternalVolumes { get; }

    /// <summary>Returns true if the given path resides on an external volume.</summary>
    bool IsExternalVolume(string path);

    /// <summary>Safely eject/unmount an external volume. Returns true on success.</summary>
    Task<bool> EjectVolumeAsync(string volumePath);

    /// <summary>Safely ejects a volume and preserves the system failure reason.</summary>
    async Task<VolumeEjectResult> EjectVolumeWithResultAsync(string volumePath)
        => new(await EjectVolumeAsync(volumePath));

    /// <summary>Raised when the external volume list changes (mount/unmount).</summary>
    event Action? VolumesChanged;
}
