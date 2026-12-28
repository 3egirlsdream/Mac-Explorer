using System;
using System.IO;

namespace MacExplorer.Platforms.Abstractions;

/// <summary>
/// Centralized cross-platform filesystem path helpers that preserve drive roots
/// on Windows (e.g. C:\) and POSIX root (/) on macOS/Linux.
/// </summary>
public static class PlatformPath
{
    public static StringComparison Comparison => OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public static StringComparer Comparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    public static bool PathsEqual(string? left, string? right) =>
        string.Equals(left, right, Comparison);

    /// <summary>
    /// Normalizes a filesystem path while preserving root directory separators
    /// ("/" on Unix, "C:\" or "\\server\share\" on Windows).
    /// </summary>
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var trimmed = path.Trim();
        if (trimmed == "/")
            return "/";

        try
        {
            var full = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, Comparison))
                return full;
            return Path.TrimEndingDirectorySeparator(full);
        }
        catch
        {
            return Path.TrimEndingDirectorySeparator(trimmed);
        }
    }

    public static string EnsureTrailingSeparator(string path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;
        return Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
    }

    public static bool IsSameOrChild(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            return false;

        var normalizedPath = Normalize(path);
        var normalizedRoot = Normalize(root);
        if (string.Equals(normalizedPath, normalizedRoot, Comparison))
            return true;

        try
        {
            var relative = Path.GetRelativePath(normalizedRoot, normalizedPath);
            if (relative == ".")
                return true;
            if (Path.IsPathRooted(relative))
                return false;

            var firstSeparator = relative.AsSpan().IndexOfAny(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var firstSegment = firstSeparator < 0 ? relative.AsSpan() : relative.AsSpan(0, firstSeparator);
            return !firstSegment.SequenceEqual("..");
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static string GetParentPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        var normalized = Normalize(path);
        var parent = Directory.GetParent(normalized);
        return parent?.FullName ?? string.Empty;
    }

    public static bool IsDriveOrRootPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = Normalize(path);
        var root = Path.GetPathRoot(normalized);
        return !string.IsNullOrEmpty(root) && string.Equals(normalized, root, Comparison);
    }

    public static string GetUserFolder(string home, string folderName)
    {
        if (RuntimePaths.TestRoot == null && OperatingSystem.IsWindows())
        {
            var resolved = folderName switch
            {
                "Desktop" => Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                "Documents" => Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "Pictures" => Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                "Music" => Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
                "Downloads" => Path.Combine(home, "Downloads"),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(resolved))
                return Normalize(resolved);
        }

        return Normalize(Path.Combine(home, folderName));
    }

    /// <summary>
    /// Formats a Windows drive root into Windows Explorer style, e.g. "本地磁盘(C:)" or "数据盘(D:)".
    /// </summary>
    public static string FormatWindowsDriveName(string rootPath, string? volumeLabel = null)
    {
        var drive = string.IsNullOrWhiteSpace(rootPath) ? "C:" : rootPath.TrimEnd('\\', '/');
        var label = volumeLabel?.Trim();
        return string.IsNullOrEmpty(label) ? $"本地磁盘({drive})" : $"{label}({drive})";
    }
}
