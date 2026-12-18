using System;
using System.IO;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsDisplayNameService : IDisplayNameService
{
    public string GetDisplayName(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return string.Empty;

        var normalized = PlatformPath.Normalize(fullPath);
        if (PlatformPath.IsDriveOrRootPath(normalized))
        {
            try
            {
                var drive = new DriveInfo(normalized);
                return PlatformPath.FormatWindowsDriveName(normalized, drive.IsReady ? drive.VolumeLabel : null);
            }
            catch
            {
                return PlatformPath.FormatWindowsDriveName(normalized);
            }
        }

        return Path.GetFileName(normalized) is { Length: > 0 } name ? name : normalized;
    }

    public string GetUserName() => Environment.UserName;

    public void RecordRename(string oldPath, string newPath) { }
}
