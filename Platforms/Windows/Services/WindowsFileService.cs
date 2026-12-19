using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FileSystemEntry = MacExplorer.Models.FileSystemEntry;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsFileService : IFileService, IBatchTrashFileService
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

    private static readonly EnumerationOptions FastEnumOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        BufferSize = 128 * 1024
    };

    private static FileSystemEnumerable<FileSystemEntry> CreateFastEnumerable(string normalizedDir)
    {
        return new FileSystemEnumerable<FileSystemEntry>(
            normalizedDir,
            (ref System.IO.Enumeration.FileSystemEntry e) =>
            {
                var nameSpan = e.FileName;
                var isDir = e.IsDirectory;
                var attrs = e.Attributes;
                var extMeta = ExtensionInternCache.ResolveFromName(nameSpan, isDir);
                var name = nameSpan.ToString();
                var isHidden = (attrs & FileAttributes.Hidden) != 0 || (name.Length > 0 && name[0] == '.');
                return new FileSystemEntry
                {
                    ParentDirectory = normalizedDir,
                    Name = name,
                    IsDirectory = isDir,
                    Size = isDir ? 0L : e.Length,
                    LastModified = e.LastWriteTimeUtc.UtcDateTime,
                    Created = e.CreationTimeUtc.UtcDateTime,
                    Extension = isDir ? string.Empty : extMeta.Extension,
                    IsHidden = isHidden,
                    IsSymbolicLink = (attrs & FileAttributes.ReparsePoint) != 0,
                    IsWritable = (attrs & FileAttributes.ReadOnly) == 0,
                    IconKey = isDir ? extMeta.BundleIconKey : extMeta.FileIconKey
                };
            },
            FastEnumOptions);
    }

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

            var results = new List<FileSystemEntry>(128);
            foreach (var entry in CreateFastEnumerable(normalized))
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(entry);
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
        var effectiveBatch = Math.Max(batchSize, 1024);
        var channel = System.Threading.Channels.Channel.CreateBounded<IReadOnlyList<FileSystemEntry>>(
            new System.Threading.Channels.BoundedChannelOptions(4)
            {
                SingleWriter = true,
                SingleReader = true,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait
            });

        var producer = Task.Run(async () =>
        {
            try
            {
                if (!Directory.Exists(normalized)) return;
                var buffer = new FileSystemEntry[effectiveBatch];
                var count = 0;
                foreach (var entry in CreateFastEnumerable(normalized))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    buffer[count++] = entry;
                    if (count == effectiveBatch)
                    {
                        await channel.Writer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                        buffer = new FileSystemEntry[effectiveBatch];
                        count = 0;
                    }
                }
                if (count > 0)
                {
                    Array.Resize(ref buffer, count);
                    await channel.Writer.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, cancellationToken);

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return batch;
        }
        finally
        {
            try { await producer.ConfigureAwait(false); } catch (OperationCanceledException) { }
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

    public async Task<string?> TrashWithResultAsync(string path)
    {
        var results = await TrashManyAsync([path]).ConfigureAwait(false);
        if (results.Count == 0) return null;
        var result = results[0];
        if (!string.IsNullOrEmpty(result.Error))
            throw new IOException(result.Error);
        return result.TrashPath;
    }

    public async Task<IReadOnlyList<BatchTrashResult>> TrashManyAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return [];
        if (RuntimePaths.TestRoot != null)
        {
            return await Task.Run<IReadOnlyList<BatchTrashResult>>(() =>
            {
                Directory.CreateDirectory(TrashDirectory);
                var results = new List<BatchTrashResult>(paths.Count);
                foreach (var p in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var normalized = PlatformPath.Normalize(p);
                    if (!File.Exists(normalized) && !Directory.Exists(normalized))
                    {
                        results.Add(new BatchTrashResult(p, null, null));
                        continue;
                    }
                    var target = EnsureUniquePath(Path.Combine(TrashDirectory, Path.GetFileName(normalized)));
                    if (Directory.Exists(normalized))
                        Directory.Move(normalized, target);
                    else
                        File.Move(normalized, target);
                    results.Add(new BatchTrashResult(p, target, null));
                }
                return results;
            }, cancellationToken).ConfigureAwait(false);
        }

        return await WindowsFileOperationNative.RecycleBatchAsync(paths, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string path, bool moveToTrash = true)
    {
        if (moveToTrash)
        {
            await TrashWithResultAsync(path).ConfigureAwait(false);
            return;
        }
        await DeletePermanentlyAsync(path).ConfigureAwait(false);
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
        var extension = isDirectory ? string.Empty : info.Extension.ToLowerInvariant();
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
            WindowsFileOperationNative.DeleteTreeFast(normalized);
        else if (File.Exists(normalized))
        {
            var attrs = File.GetAttributes(normalized);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(normalized, FileAttributes.Normal);
            File.Delete(normalized);
        }
    }

    private static bool TryMoveToRecycleBin(string path)
    {
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = FO_DELETE,
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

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
