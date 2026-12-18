using System;
using System.IO;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows metadata service backed by filesystem info and in-process COM IPropertyStore
/// (image dimensions, EXIF camera/GPS, video/audio duration/bitrate, document page count).
/// </summary>
public sealed class WindowsMetadataService : IMetadataService
{
    public Task<FileMetadata> GetMetadataAsync(string path)
    {
        return Task.Run(() =>
        {
            if (Directory.Exists(path))
            {
                var dir = new DirectoryInfo(path);
                return new FileMetadata
                {
                    FullPath = dir.FullName,
                    Name = dir.Name,
                    Kind = FileKindNames.Get(new FileSystemEntry { FullPath = dir.FullName, Name = dir.Name, IsDirectory = true }),
                    Size = 0,
                    FormattedSize = "--",
                    Created = dir.CreationTime,
                    LastModified = dir.LastWriteTime,
                    LastAccessed = dir.LastAccessTime,
                    Permissions = FormatAttributes(dir.Attributes),
                    Owner = TryReadOwner(dir.FullName, isDirectory: true)
                };
            }

            if (File.Exists(path))
            {
                var file = new FileInfo(path);
                var ext = file.Extension.TrimStart('.').ToLowerInvariant();
                var shell = WindowsShellNative.ReadPropertyStoreMetadata(file.FullName);
                return new FileMetadata
                {
                    FullPath = file.FullName,
                    Name = file.Name,
                    Kind = FileKindNames.Get(new FileSystemEntry { FullPath = file.FullName, Name = file.Name, IsDirectory = false, Extension = ext }),
                    Size = file.Length,
                    FormattedSize = FormatSize(file.Length),
                    Created = file.CreationTime,
                    LastModified = file.LastWriteTime,
                    LastAccessed = file.LastAccessTime,
                    Permissions = FormatAttributes(file.Attributes),
                    Owner = TryReadOwner(file.FullName, isDirectory: false),
                    ContentType = shell.ContentType,
                    ImageInfo = shell.ImageInfo
                };
            }

            return new FileMetadata { FullPath = path, Name = Path.GetFileName(path) };
        });
    }

    private static string FormatAttributes(FileAttributes attributes)
    {
        var flags = new System.Collections.Generic.List<string>(4);
        if ((attributes & FileAttributes.ReadOnly) != 0) flags.Add("只读");
        if ((attributes & FileAttributes.Hidden) != 0) flags.Add("隐藏");
        if ((attributes & FileAttributes.System) != 0) flags.Add("系统");
        if ((attributes & FileAttributes.Archive) != 0) flags.Add("存档");
        return flags.Count == 0 ? "正常" : string.Join(" · ", flags);
    }

    private static string TryReadOwner(string fullPath, bool isDirectory)
    {
        try
        {
            var security = isDirectory
                ? (System.Security.AccessControl.FileSystemSecurity)new DirectoryInfo(fullPath).GetAccessControl()
                : new FileInfo(fullPath).GetAccessControl();
            var owner = security.GetOwner(typeof(System.Security.Principal.NTAccount));
            return owner?.Value ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{size:0.##} {units[unit]}";
    }
}
