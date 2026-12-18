using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Milestone 0 Windows volume monitor (upgraded to WM_DEVICECHANGE + CM_Request_Device_EjectW in M4).
/// </summary>
public sealed class WindowsVolumeMonitorService : IVolumeMonitorService
{
    public event Action? VolumesChanged;

    public IReadOnlyList<VolumeInfo> ExternalVolumes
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
                    var isSystemDrive = string.Equals(root, systemRoot, StringComparison.OrdinalIgnoreCase);
                    var isRemovable = drive.DriveType is DriveType.Removable or DriveType.CDRom;
                    var isNetwork = drive.DriveType == DriveType.Network;
                    var isAdditionalFixed = drive.DriveType == DriveType.Fixed && !isSystemDrive;
                    if (!isRemovable && !isNetwork && !isAdditionalFixed)
                        continue;

                    var label = Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(root, drive.VolumeLabel);

                    list.Add(new VolumeInfo
                    {
                        Path = root,
                        DisplayName = label,
                        IsExternal = isRemovable || isAdditionalFixed,
                        IsNetwork = isNetwork,
                        IsRemovable = isRemovable
                    });
                }
            }
            catch { }
            return list;
        }
    }

    public bool IsExternalVolume(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var root = Path.GetPathRoot(PlatformPath.Normalize(path));
        if (string.IsNullOrEmpty(root))
            return false;
        return ExternalVolumes.Any(v => string.Equals(v.Path, root, StringComparison.OrdinalIgnoreCase));
    }

    public Task<bool> EjectVolumeAsync(string volumePath)
        => Task.FromResult(false);

    public void Dispose()
    {
        VolumesChanged = null;
    }
}
