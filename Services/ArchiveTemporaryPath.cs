using System;
using System.IO;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services;

internal static class ArchiveTemporaryPath
{
    internal const string FolderName = "MacExplorer-archive-temp";

    public static string CreateRoot(string temporaryDirectory)
        => Path.Combine(temporaryDirectory, FolderName, Guid.NewGuid().ToString("N"));

    public static bool IsOwnedGuidRoot(string? root, string temporaryDirectory)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(temporaryDirectory))
            return false;
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var baseDirectory = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(temporaryDirectory, FolderName)));
            return string.Equals(Path.GetDirectoryName(fullRoot), baseDirectory, PlatformPath.Comparison)
                   && Guid.TryParseExact(Path.GetFileName(fullRoot), "N", out _);
        }
        catch
        {
            return false;
        }
    }

    public static bool Contains(string? root, string? path)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(fullPath, fullRoot, PlatformPath.Comparison))
                return true;
            var prefix = Path.EndsInDirectorySeparator(fullRoot)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(prefix, PlatformPath.Comparison);
        }
        catch
        {
            return false;
        }
    }
}
