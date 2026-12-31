using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AwAUI.Platform;
using MacExplorer.Services;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// 1:1 port of Services/FileDropPolicy.cs for AwAUI drag-and-drop validation:
/// - Rejects empty/invalid targets
/// - Rejects dropping a folder into itself or any descendant (prefix separator safe)
/// - Forces Copy when source or target is remote (VirtualPath.IsRemotePath) or when Option/Alt is held
/// - Forces Copy when crossing volumes (caller passes crossVolume = true)
/// - Treats same-directory drops as no-ops (DragDropEffects.None)
/// </summary>
public static class FileDropPolicy
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static DragDropEffects GetEffect(
        IReadOnlyList<string> sources,
        string targetDirectory,
        DragDropEffects allowedEffects = DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link,
        KeyModifiers modifiers = KeyModifiers.None,
        bool forceCopyCrossVolume = false)
    {
        if (sources == null || sources.Count == 0 || string.IsNullOrWhiteSpace(targetDirectory))
            return DragDropEffects.None;

        // Dropping onto a collection or ZIP never removes the original file.
        if (TagPathHelper.TryParse(targetDirectory, out _))
            return sources.All(MacExplorer.Services.Impl.FileTagService.IsSupportedPath)
                ? allowedEffects & DragDropEffects.Copy : DragDropEffects.None;
        if (ArchivePathHelper.IsArchivePath(targetDirectory))
            return sources.All(Path.IsPathFullyQualified)
                ? allowedEffects & DragDropEffects.Copy : DragDropEffects.None;

        var targetIsRemote = VirtualPath.IsRemotePath(targetDirectory);
        if (!targetIsRemote && !Path.IsPathFullyQualified(targetDirectory))
            return DragDropEffects.None;

        var anyRemote = targetIsRemote;
        var allSameDestination = true;

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (string.IsNullOrWhiteSpace(source))
                return DragDropEffects.None;

            if (IsSelfOrDescendant(source, targetDirectory))
                return DragDropEffects.None;

            if (VirtualPath.IsRemotePath(source))
                anyRemote = true;

            if (!IsSameDestination(source, targetDirectory))
                allSameDestination = false;
        }

        // Option / Alt explicitly forces Copy even inside same volume or same directory.
        var optionHeld = modifiers.HasFlag(KeyModifiers.Alt);

        if (anyRemote)
            return allowedEffects & DragDropEffects.Copy;

        if (allSameDestination && !optionHeld)
            return DragDropEffects.None;

        if (optionHeld || forceCopyCrossVolume)
            return allowedEffects & DragDropEffects.Copy;

        return allowedEffects.HasFlag(DragDropEffects.Move)
            ? DragDropEffects.Move
            : (allowedEffects & DragDropEffects.Copy);
    }

    public static bool IsSameDestination(string sourcePath, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetDirectory))
            return false;

        if (VirtualPath.IsRemotePath(sourcePath) || VirtualPath.IsRemotePath(targetDirectory))
            return false;

        var normalizedSource = NormalizeLocalPath(sourcePath);
        var normalizedTarget = NormalizeLocalPath(targetDirectory);
        if (normalizedSource == null || normalizedTarget == null)
            return false;

        var parent = Path.GetDirectoryName(normalizedSource);
        if (string.IsNullOrEmpty(parent))
            return false;

        var normalizedParent = TrimSeparator(parent);
        return string.Equals(normalizedParent, normalizedTarget, PathComparison);
    }

    public static bool IsSelfOrDescendant(string sourcePath, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || string.IsNullOrWhiteSpace(targetDirectory))
            return true;

        var sourceRemote = VirtualPath.IsRemotePath(sourcePath);
        var targetRemote = VirtualPath.IsRemotePath(targetDirectory);
        if (sourceRemote || targetRemote)
        {
            if (!sourceRemote || !targetRemote)
                return false;

            var (srcServer, srcRemotePath) = VirtualPath.ParseRemotePath(sourcePath);
            var (dstServer, dstRemotePath) = VirtualPath.ParseRemotePath(targetDirectory);
            if (string.IsNullOrEmpty(srcServer) || string.IsNullOrEmpty(dstServer))
                return false;

            if (!string.Equals(srcServer, dstServer, StringComparison.Ordinal))
                return false;

            var s = TrimRemote(srcRemotePath);
            var t = TrimRemote(dstRemotePath);
            return string.Equals(t, s, StringComparison.Ordinal)
                || t.StartsWith(s == "/" ? "/" : s + "/", StringComparison.Ordinal);
        }

        var parent = NormalizeLocalPath(sourcePath);
        var target = NormalizeLocalPath(targetDirectory);
        if (parent == null || target == null)
            return true;

        if (string.Equals(target, parent, PathComparison))
            return true;

        var prefix = parent.EndsWith(Path.DirectorySeparatorChar)
            ? parent
            : parent + Path.DirectorySeparatorChar;
        return target.StartsWith(prefix, PathComparison);
    }

    public static bool AreSameVolume(string pathA, string pathB)
    {
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
            return true;
        if (VirtualPath.IsRemotePath(pathA) || VirtualPath.IsRemotePath(pathB))
            return false;
        try
        {
            var rootA = Path.GetPathRoot(Path.GetFullPath(pathA));
            var rootB = Path.GetPathRoot(Path.GetFullPath(pathB));
            if (!string.Equals(rootA, rootB, PathComparison))
                return false;
            if (!OperatingSystem.IsWindows())
            {
                // On macOS /Volumes/<name> denotes distinct mounted volumes under root "/".
                return string.Equals(GetMacVolumeRoot(pathA), GetMacVolumeRoot(pathB), StringComparison.Ordinal);
            }
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static string GetMacVolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        const string volumesPrefix = "/Volumes/";
        if (!full.StartsWith(volumesPrefix, StringComparison.Ordinal))
            return "/";
        var rest = full.AsSpan(volumesPrefix.Length);
        var slash = rest.IndexOf('/');
        return slash < 0 ? full : full[..(volumesPrefix.Length + slash)];
    }

    private static string? NormalizeLocalPath(string path)
    {
        try
        {
            return TrimSeparator(Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }

    private static string TrimSeparator(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return string.IsNullOrEmpty(trimmed) ? Path.GetPathRoot(path) ?? path : trimmed;
    }

    private static string TrimRemote(string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath)) return "/";
        var trimmed = remotePath.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }
}
