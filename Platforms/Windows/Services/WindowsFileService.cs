using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsFileService : IFileService
{
    public string HomeDirectory => RuntimePaths.HomeDirectory;

    public string RootDirectory
    {
        get
        {
            if (RuntimePaths.TestRoot is { } testRoot)
                return testRoot;
            return Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        }
    }

    public string TrashDirectory => RuntimePaths.TestRoot is { } testRoot
        ? Path.Combine(testRoot, ".Trash")
        : Path.Combine(HomeDirectory, ".Trash");

    public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<FileSystemEntry>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
                return [];

            var normalized = PlatformPath.Normalize(path);
            if (!Directory.Exists(normalized))
                return [];

            var results = new List<FileSystemEntry>();
            var dirInfo = new DirectoryInfo(normalized);
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false
            };

            foreach (var info in dirInfo.EnumerateFileSystemInfos("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(ToEntry(info));
            }
            return results;
        }, cancellationToken);
    }

    public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
        string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
            yield break;

        var normalized = PlatformPath.Normalize(path);
        if (!Directory.Exists(normalized))
            yield break;

        var entries = await GetDirectoryContentsAsync(normalized, cancellationToken).ConfigureAwait(false);
        var effectiveBatch = Math.Max(1, batchSize);
        for (var i = 0; i < entries.Count; i += effectiveBatch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(effectiveBatch, entries.Count - i);
            var batch = new FileSystemEntry[count];
            for (var j = 0; j < count; j++)
                batch[j] = entries[i + j];
            yield return batch;
        }
    }

    public Task<FileSystemEntry?> GetEntryAsync(string path)
    {
        return Task.Run<FileSystemEntry?>(() =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            var normalized = PlatformPath.Normalize(path);
            if (Directory.Exists(normalized))
                return ToEntry(new DirectoryInfo(normalized));
            if (File.Exists(normalized))
                return ToEntry(new FileInfo(normalized));
            return null;
        });
    }

    public Task<bool> ExistsAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Task.FromResult(false);
        var normalized = PlatformPath.Normalize(path);
        return Task.FromResult(File.Exists(normalized) || Directory.Exists(normalized));
    }

    public Task<string> CreateFolderAsync(string parentPath, string name)
    {
        return Task.Run(() =>
        {
            var target = CombinePath(parentPath, name);
            var unique = EnsureUniquePath(target);
            Directory.CreateDirectory(unique);
            return unique;
        });
    }

    public Task<string> CreateFileAsync(string parentPath, string name)
        => CreateFileWithContentAsync(parentPath, name, []);

    public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        => NewFileWriter.WriteAsync(CombinePath(parentPath, name),
            (stream, ct) => NewFileWriter.WriteContentAsync(stream, content, ct));

    public Task DeleteAsync(string path, bool moveToTrash = true)
    {
        return Task.Run(() =>
        {
            var normalized = PlatformPath.Normalize(path);
            if (!File.Exists(normalized) && !Directory.Exists(normalized))
                return;

            if (moveToTrash && RuntimePaths.TestRoot == null)
            {
                if (TryMoveToRecycleBin(normalized))
                    return;
            }

            if (moveToTrash && RuntimePaths.TestRoot != null)
            {
                Directory.CreateDirectory(TrashDirectory);
                var target = EnsureUniquePath(Path.Combine(TrashDirectory, Path.GetFileName(normalized)));
                if (Directory.Exists(normalized))
                    Directory.Move(normalized, target);
                else
                    File.Move(normalized, target);
                return;
            }

            DeletePermanentlyCore(normalized);
        });
    }

    public Task DeletePermanentlyAsync(string path)
        => Task.Run(() => DeletePermanentlyCore(PlatformPath.Normalize(path)));

    public Task EmptyTrashAsync()
    {
        return Task.Run(() =>
        {
            if (RuntimePaths.TestRoot != null)
            {
                if (Directory.Exists(TrashDirectory))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(TrashDirectory))
                        DeletePermanentlyCore(entry);
                }
                return;
            }

            SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
        });
    }

    public Task RenameAsync(string path, string newName)
    {
        return Task.Run(() =>
        {
            var normalized = PlatformPath.Normalize(path);
            var parent = GetParentPath(normalized);
            var destination = CombinePath(parent, newName);
            if (string.Equals(normalized, destination, StringComparison.Ordinal))
                return;

            if (Directory.Exists(normalized))
            {
                if (string.Equals(normalized, destination, StringComparison.OrdinalIgnoreCase))
                {
                    var temp = CombinePath(parent, $".mexplorer-rename-{Guid.NewGuid():N}");
                    Directory.Move(normalized, temp);
                    Directory.Move(temp, destination);
                }
                else
                {
                    Directory.Move(normalized, destination);
                }
            }
            else if (File.Exists(normalized))
            {
                if (string.Equals(normalized, destination, StringComparison.OrdinalIgnoreCase))
                {
                    var temp = CombinePath(parent, $".mexplorer-rename-{Guid.NewGuid():N}");
                    File.Move(normalized, temp);
                    File.Move(temp, destination);
                }
                else
                {
                    File.Move(normalized, destination);
                }
            }
        });
    }

    public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
        => MoveWithProgressAsync([sourcePath], destinationDirectory);

    public Task CopyAsync(string sourcePath, string destinationDirectory)
        => CopyWithProgressAsync(sourcePath, destinationDirectory);

    public Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => LocalFileCopy.Copy(sourcePath, destinationDirectory, progress, ct), ct);

    public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => LocalFileMove.Move(sourcePaths, destinationDirectory, progress, ct), ct);

    public string GetParentPath(string path) => PlatformPath.GetParentPath(path);

    public string CombinePath(string directory, string name) => Path.Combine(directory, name);

    public IReadOnlyList<string> GetVolumes()
    {
        if (RuntimePaths.TestRoot is { } testRoot)
            return [testRoot];

        try
        {
            return DriveInfo.GetDrives()
                .Where(d => d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .ToArray();
        }
        catch
        {
            return [RootDirectory];
        }
    }

    public Task ResolveAppIconsAsync(
        IEnumerable<FileSystemEntry> entries,
        Action? onBatchResolved = null,
        CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    public bool IsCrossVolume(string sourcePath, string destinationPath)
    {
        var sourceRoot = Path.GetPathRoot(PlatformPath.Normalize(sourcePath));
        var destRoot = Path.GetPathRoot(PlatformPath.Normalize(destinationPath));
        return !string.Equals(sourceRoot, destRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static FileSystemEntry ToEntry(FileSystemInfo info)
    {
        var isDirectory = info is DirectoryInfo;
        var extension = isDirectory ? string.Empty : info.Extension.TrimStart('.').ToLowerInvariant();
        var attrs = info.Attributes;
        var isHidden = attrs.HasFlag(FileAttributes.Hidden) || info.Name.StartsWith('.');
        var isSymlink = attrs.HasFlag(FileAttributes.ReparsePoint);
        var size = info is FileInfo file ? SafeLength(file) : 0L;

        return new FileSystemEntry
        {
            FullPath = info.FullName,
            Name = info.Name,
            IsDirectory = isDirectory,
            Size = size,
            LastModified = info.LastWriteTime,
            Created = info.CreationTime,
            Extension = extension,
            IsHidden = isHidden,
            IsSymbolicLink = isSymlink,
            IsWritable = !attrs.HasFlag(FileAttributes.ReadOnly),
            IconKey = isDirectory
                ? FileIconResolver.ResolveBundleIconKey(extension)
                : FileIconResolver.ResolveIconKey(extension)
        };
    }

    private static long SafeLength(FileInfo file)
    {
        try { return file.Length; }
        catch { return 0; }
    }

    private static string EnsureUniquePath(string target)
    {
        if (!File.Exists(target) && !Directory.Exists(target))
            return target;

        var dir = Path.GetDirectoryName(target) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(target);
        var ext = Path.GetExtension(target);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
        return Path.Combine(dir, $"{name}-{Guid.NewGuid():N}{ext}");
    }

    private static void DeletePermanentlyCore(string normalized)
    {
        if (Directory.Exists(normalized))
            Directory.Delete(normalized, recursive: true);
        else if (File.Exists(normalized))
            File.Delete(normalized);
    }

    private static bool TryMoveToRecycleBin(string path)
    {
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);
}
