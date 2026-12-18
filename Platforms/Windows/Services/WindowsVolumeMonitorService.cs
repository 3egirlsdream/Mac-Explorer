using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows volume monitor: exposes additional local disks (e.g. D:, E:) under Locations
/// and external/removable/network drives (including driveless UNC mounts) under Mounts.
/// </summary>
public sealed class WindowsVolumeMonitorService : IVolumeMonitorService
{
    public event Action? VolumesChanged;

    public WindowsVolumeMonitorService()
    {
        WindowsNetworkNative.MountedVolumesChanged += NotifyVolumesChanged;
    }

    public IReadOnlyList<VolumeInfo> LocalVolumes
    {
        get
        {
            if (RuntimePaths.TestRoot != null)
                return [];

            var list = new List<VolumeInfo>();
            try
            {
                var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady)
                        continue;

                    var root = drive.RootDirectory.FullName;
                    if (string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Ram) || WindowsDiskNative.IsExternalDrive(drive))
                        continue;

                    list.Add(new VolumeInfo
                    {
                        Path = root,
                        DisplayName = PlatformPath.FormatWindowsDriveName(root, drive.VolumeLabel),
                        IsExternal = false,
                        IsNetwork = false,
                        IsRemovable = false
                    });
                }
            }
            catch { }
            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
            return list;
        }
    }

    public IReadOnlyList<VolumeInfo> ExternalVolumes
    {
        get
        {
            if (RuntimePaths.TestRoot != null)
                return [];

            var list = new List<VolumeInfo>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType == DriveType.Network)
                        continue;
                    if (!drive.IsReady || !WindowsDiskNative.IsExternalDrive(drive))
                        continue;

                    var root = drive.RootDirectory.FullName;
                    var isRemovable = drive.DriveType is DriveType.Removable or DriveType.CDRom
                        || drive.DriveType == DriveType.Fixed;

                    if (seenPaths.Add(root))
                    {
                        list.Add(new VolumeInfo
                        {
                            Path = root,
                            DisplayName = PlatformPath.FormatWindowsDriveName(root, drive.VolumeLabel),
                            IsExternal = true,
                            IsNetwork = false,
                            IsRemovable = isRemovable
                        });
                    }
                }
            }
            catch { }

            try
            {
                foreach (var netVol in WindowsNetworkNative.GetMountedNetworkVolumes())
                {
                    if (seenPaths.Add(netVol.Path))
                        list.Add(netVol);
                }
            }
            catch { }

            list.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
            return list;
        }
    }

    public bool IsExternalVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = PlatformPath.Normalize(path);
        return ExternalVolumes.Any(v => DirectoryAccess.IsWithin(normalized, v.Path));
    }

    public async Task<bool> EjectVolumeAsync(string volumePath)
        => (await EjectVolumeWithResultAsync(volumePath)).Success;

    public Task<VolumeEjectResult> EjectVolumeWithResultAsync(string volumePath)
    {
        if (string.IsNullOrWhiteSpace(volumePath))
            return Task.FromResult(new VolumeEjectResult(false));

        return Task.Run(() =>
        {
            if (IsNetworkVolumePath(volumePath))
                return WindowsNetworkNative.UnmountWithResult(volumePath);

            var ok = WindowsDiskNative.TryEjectDrive(volumePath);
            if (ok)
                NotifyVolumesChanged();
            return new VolumeEjectResult(ok);
        });
    }

    internal void NotifyVolumesChanged()
    {
        VolumesChanged?.Invoke();
    }

    private static bool IsNetworkVolumePath(string volumePath)
    {
        if (volumePath.StartsWith(@"\\", StringComparison.Ordinal))
            return true;

        try
        {
            var root = Path.GetPathRoot(volumePath);
            if (!string.IsNullOrEmpty(root) && root.Length >= 2 && root[1] == ':')
                return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch { }

        return false;
    }

    public void Dispose()
    {
        WindowsNetworkNative.MountedVolumesChanged -= NotifyVolumesChanged;
        VolumesChanged = null;
    }
}
