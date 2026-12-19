using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Platforms.Windows.Native;

internal sealed record WindowsLocalVolumeSnapshot(
    IReadOnlyList<VolumeInfo> LocalVolumes,
    IReadOnlyList<VolumeInfo> LocalExternalVolumes,
    IReadOnlyList<DiskInfo> LocalDisks,
    DateTime CapturedUtc);

internal sealed record WindowsNetworkVolumeSnapshot(
    IReadOnlyList<VolumeInfo> NetworkVolumes,
    IReadOnlyList<DiskInfo> NetworkDisks,
    DateTime CapturedUtc);

/// <summary>
/// Single-pass cache uniting Windows drive enumeration for both the sidebar and Home storage cards.
/// Keeps fast local drives strictly separated from WNet / mapped network drives so sleeping NAS shares
/// never stall local volume display or startup.
/// </summary>
internal static class WindowsVolumeSnapshotCache
{
    private static readonly TimeSpan LocalCacheTtl = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan NetworkCacheTtl = TimeSpan.FromSeconds(5);

    private static readonly object LocalGate = new();
    private static readonly object NetworkGate = new();
    private static WindowsLocalVolumeSnapshot? _localSnapshot;
    private static WindowsNetworkVolumeSnapshot? _networkSnapshot;

    public static void Invalidate()
    {
        lock (LocalGate) _localSnapshot = null;
        lock (NetworkGate) _networkSnapshot = null;
    }

    public static void InvalidateNetwork()
    {
        lock (NetworkGate) _networkSnapshot = null;
    }

    public static WindowsLocalVolumeSnapshot? TryGetCachedLocal()
    {
        lock (LocalGate) return _localSnapshot;
    }

    public static WindowsNetworkVolumeSnapshot? TryGetCachedNetwork()
    {
        lock (NetworkGate) return _networkSnapshot;
    }

    public static WindowsLocalVolumeSnapshot GetOrScanLocal(bool forceRefresh = false)
    {
        lock (LocalGate)
        {
            var now = DateTime.UtcNow;
            if (!forceRefresh && _localSnapshot is { } cached && now - cached.CapturedUtc < LocalCacheTtl)
                return cached;

            var scanned = ScanLocal();
            _localSnapshot = scanned;
            return scanned;
        }
    }

    public static WindowsNetworkVolumeSnapshot GetOrScanNetwork(bool forceRefresh = false)
    {
        lock (NetworkGate)
        {
            var now = DateTime.UtcNow;
            if (!forceRefresh && _networkSnapshot is { } cached && now - cached.CapturedUtc < NetworkCacheTtl)
                return cached;

            var scanned = ScanNetwork();
            _networkSnapshot = scanned;
            return scanned;
        }
    }

    private static WindowsLocalVolumeSnapshot ScanLocal()
    {
        var localVolumes = new List<VolumeInfo>();
        var localExternalVolumes = new List<VolumeInfo>();
        var localDisks = new List<DiskInfo>();
        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType == DriveType.Network)
                    continue;
                if (!WindowsDiskNative.TryReadDiskInfo(drive, out var disk, out var isExternal))
                    continue;

                localDisks.Add(disk);
                var root = disk.Path;

                if (isExternal)
                {
                    localExternalVolumes.Add(new VolumeInfo
                    {
                        Path = root,
                        DisplayName = disk.Name,
                        IsExternal = true,
                        IsNetwork = false,
                        IsRemovable = drive.DriveType is DriveType.Removable or DriveType.CDRom or DriveType.Fixed
                    });
                }
                else if (!string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase)
                    && drive.DriveType is DriveType.Fixed or DriveType.Ram)
                {
                    localVolumes.Add(new VolumeInfo
                    {
                        Path = root,
                        DisplayName = disk.Name,
                        IsExternal = false,
                        IsNetwork = false,
                        IsRemovable = false
                    });
                }
            }
            catch
            {
                // Skip drives that disconnect or deny access during enumeration.
            }
        }

        localVolumes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        localExternalVolumes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return new WindowsLocalVolumeSnapshot(localVolumes, localExternalVolumes, localDisks, DateTime.UtcNow);
    }

    private static WindowsNetworkVolumeSnapshot ScanNetwork()
    {
        var networkVolumes = new List<VolumeInfo>();
        var networkDisks = new List<DiskInfo>();
        try
        {
            networkVolumes.AddRange(WindowsNetworkNative.GetMountedNetworkVolumes());
        }
        catch { }

        foreach (var vol in networkVolumes)
        {
            if (vol.Path.Length < 2 || vol.Path[1] != ':')
                continue;
            try
            {
                var drive = new DriveInfo(vol.Path);
                if (WindowsDiskNative.TryReadDiskInfo(drive, out var disk, out _))
                    networkDisks.Add(disk);
            }
            catch { }
        }

        networkVolumes.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return new WindowsNetworkVolumeSnapshot(networkVolumes, networkDisks, DateTime.UtcNow);
    }
}
