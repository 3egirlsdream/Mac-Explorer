using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services;
// Foundation removed for Avalonia
using System.Diagnostics;
using System.Text.Json;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace MacExplorer.Platforms.MacCatalyst.Services;

public class MacFileService : IFileService, IBatchTrashFileService
{
    private readonly string _iconCacheDir;
    private readonly Func<string[], MacOS.MacSandboxNative.PackageInfo[]> _packageProbe;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Action<int>?, MacOS.MacSandboxNative.NativeTrashResult[]> _trashMany;
    public MacFileService() : this(MacOS.MacSandboxNative.DirectoryPackages) { }

    internal MacFileService(
        Func<string[], MacOS.MacSandboxNative.PackageInfo[]> packageProbe,
        Func<IReadOnlyList<string>, CancellationToken, Action<int>?, MacOS.MacSandboxNative.NativeTrashResult[]>? trashMany = null)
    {
        _packageProbe = packageProbe;
        _trashMany = trashMany ?? MacOS.MacSandboxNative.TrashMany;
        _iconCacheDir = Path.Combine(
            RuntimePaths.CacheDirectory, "icon-cache");
        if (!Directory.Exists(_iconCacheDir))
            Directory.CreateDirectory(_iconCacheDir);
    }

    public string HomeDirectory => RuntimePaths.HomeDirectory;
    public string RootDirectory => RuntimePaths.TestRoot ?? "/";
    // Use a sentinel path for trash - actual enumeration uses Finder AppleScript
    public string TrashDirectory => VirtualPath.SystemTrash;

    public async Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
    {
        if (path == TrashDirectory) DistributionChannel.RequireWebsite("浏览全局废纸篓");
        else DirectoryAccess.Current.EnsureAccess(path);
        return await Task.Run(() =>
        {
            var entries = new List<FileSystemEntry>();
            var packages = new MacDirectoryPackages.Batch(_packageProbe, cancellationToken);

            try
            {
                // Trash: use Finder AppleScript (macOS SIP protects ~/.Trash)
                if (path == TrashDirectory)
                {
                    return EnumerateTrashViaFinder(cancellationToken);
                }

                if (!Directory.Exists(path))
                    return entries;

                var knownNames = path == "/Applications" || path.StartsWith("/Applications/", StringComparison.Ordinal)
                    ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                    : null;

                var bulkStartCount = entries.Count;
                if (!TryEnumerateBulk(path, packages, entry =>
                {
                    entries.Add(entry);
                    knownNames?.Add(entry.Name);
                }, cancellationToken))
                {
                    if (entries.Count > bulkStartCount)
                        entries.RemoveRange(bulkStartCount, entries.Count - bulkStartCount);
                    knownNames?.Clear();
                    foreach (var existing in entries)
                        knownNames?.Add(existing.Name);
                    foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        var entry = CreateEntryForEnumeration(info, packages);
                        if (entry != null)
                        {
                            entries.Add(entry);
                            knownNames?.Add(entry.Name);
                        }
                    }
                }

                // Merge visible sibling iCloud app container Documents folders when browsing iCloud Drive root.
                if (IsICloudDriveRoot(path))
                {
                    var existingNames = new HashSet<string>(entries.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
                    foreach (var container in EnumerateICloudContainerEntries())
                    {
                        if (existingNames.Add(container.Name))
                            entries.Add(container);
                    }
                }

                // Merge /System/Applications counterpart when browsing under /Applications
                if (knownNames != null)
                {
                    var systemPath = "/System" + path;
                    if (DirectoryAccess.Current.CanAccess(systemPath) && Directory.Exists(systemPath))
                    {
                        try
                        {
                            if (!TryEnumerateBulk(systemPath, packages, entry =>
                            {
                                if (!entry.Name.StartsWith('.') && knownNames.Add(entry.Name))
                                    entries.Add(entry);
                            }, cancellationToken))
                            {
                                foreach (var info in new DirectoryInfo(systemPath).EnumerateFileSystemInfos())
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    var name = info.Name;
                                    if (name.StartsWith('.') || !knownNames.Add(name)) continue;
                                    var entry = CreateEntryForEnumeration(info, packages);
                                    if (entry != null) entries.Add(entry);
                                }
                            }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (UnauthorizedAccessException) { }
                        catch (IOException) { }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Return whatever entries we collected
            }

            packages.Flush();
            return entries;
        }, cancellationToken);
    }

    public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
        string path,
        int batchSize = 256,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (path == TrashDirectory) DistributionChannel.RequireWebsite("浏览全局废纸篓");
        else DirectoryAccess.Current.EnsureAccess(path);
        batchSize = Math.Clamp(batchSize, 32, 1024);
        if (path == TrashDirectory)
        {
            var trashEntries = await GetDirectoryContentsAsync(path, cancellationToken);
            if (trashEntries.Count > 0) yield return trashEntries;
            yield break;
        }

        if (!Directory.Exists(path)) yield break;

        // Directory enumeration and attribute reads are blocking IO; run them on a
        // background producer so the caller's thread only materializes batches.
        var channel = Channel.CreateBounded<IReadOnlyList<FileSystemEntry>>(
            new BoundedChannelOptions(Math.Max(2, Environment.ProcessorCount)) { SingleReader = true });
        using var producerCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var producerToken = producerCancellation.Token;
        var producer = Task.Run(async () =>
        {
            try
            {
                await EnumerateBatchesToChannelAsync(path, batchSize, channel.Writer, producerToken);
                channel.Writer.TryComplete();
            }
            catch (OperationCanceledException)
            {
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        });

        try
        {
            await foreach (var batch in channel.Reader.ReadAllAsync(cancellationToken))
                yield return batch;
        }
        finally
        {
            producerCancellation.Cancel();
            try { await producer; } catch { /* surfaced via the channel or cancelled */ }
        }
    }

    private async Task EnumerateBatchesToChannelAsync(
        string path,
        int batchSize,
        ChannelWriter<IReadOnlyList<FileSystemEntry>> writer,
        CancellationToken cancellationToken)
    {
        var batch = new List<FileSystemEntry>(batchSize);
        var packages = new MacDirectoryPackages.Batch(_packageProbe, cancellationToken);
        var systemPath = path == "/Applications" || path.StartsWith("/Applications/", StringComparison.Ordinal)
            ? "/System" + path : null;
        var knownNames = systemPath != null && DirectoryAccess.Current.CanAccess(systemPath) && Directory.Exists(systemPath)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var emittedAny = false;
        HashSet<string>? emittedNames = null;
        if (!TryEnumerateBulk(path, packages, entry =>
        {
            if (cancellationToken.IsCancellationRequested) return;
            batch.Add(entry);
            knownNames?.Add(entry.Name);
            if (batch.Count >= batchSize)
            {
                packages.Flush();
                var arr = batch.ToArray();
                batch.Clear();
                if (cancellationToken.IsCancellationRequested) return;
                writer.WriteAsync(arr, cancellationToken).AsTask().GetAwaiter().GetResult();
                emittedAny = true;
                emittedNames ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var emitted in arr) emittedNames.Add(emitted.Name);
            }
        }, cancellationToken))
        {
            if (!emittedAny)
                batch.Clear();
            else
            {
                emittedNames ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var pending in batch) emittedNames.Add(pending.Name);
            }
            foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (emittedNames != null && emittedNames.Contains(info.Name)) continue;
                var entry = CreateEntryForEnumeration(info, packages);

                if (entry != null)
                {
                    batch.Add(entry);
                    knownNames?.Add(entry.Name);
                }
                if (batch.Count < batchSize) continue;
                packages.Flush();
                await writer.WriteAsync(batch.ToArray(), cancellationToken);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            packages.Flush();
            await writer.WriteAsync(batch.ToArray(), cancellationToken);
            batch.Clear();
        }

        if (knownNames != null && systemPath != null)
        {
            foreach (var info in new DirectoryInfo(systemPath).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = info.Name;
                if (name.StartsWith('.') || !knownNames.Add(name)) continue;
                var systemEntry = CreateEntryForEnumeration(info, packages);
                if (systemEntry == null) continue;
                batch.Add(systemEntry);
                if (batch.Count < batchSize) continue;
                packages.Flush();
                await writer.WriteAsync(batch.ToArray(), cancellationToken);
                batch.Clear();
            }
        }

        if (IsICloudDriveRoot(path))
        {
            foreach (var container in EnumerateICloudContainerEntries())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (emittedNames != null && emittedNames.Contains(container.Name)) continue;
                batch.Add(container);
                if (batch.Count < batchSize) continue;
                packages.Flush();
                await writer.WriteAsync(batch.ToArray(), cancellationToken);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            packages.Flush();
            await writer.WriteAsync(batch.ToArray(), cancellationToken);
        }
    }

    internal static bool IsICloudDriveRoot(string path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(path)) return false;
        var root = MacOS.MacSandboxNative.ICloudDrivePath();
        if (string.IsNullOrWhiteSpace(root)) return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(path),
            Path.TrimEndingDirectorySeparator(root),
            StringComparison.Ordinal);
    }

    private static List<FileSystemEntry> EnumerateICloudContainerEntries()
    {
        var containers = MacOS.MacSandboxNative.EnumerateICloudContainers();
        if (containers.Length == 0) return [];
        var list = new List<FileSystemEntry>(containers.Length);
        foreach (var c in containers)
        {
            list.Add(new FileSystemEntry
            {
                FullPath = c.DocumentsPath,
                Name = c.DisplayName,
                IsDirectory = true,
                Size = 0L,
                LastModified = FromUnixTimespecSafe(c.MtimeSec, 0),
                Created = FromUnixTimespecSafe(c.CtimeSec, 0),
                IsReadable = true,
                IsWritable = true,
                IsCloudOnly = c.IsCloudOnly,
                Package = DirectoryPackage.Folder,
                IconKey = "folder"
            });
        }
        return list;
    }

    private List<FileSystemEntry> EnumerateTrashViaFinder(CancellationToken ct)
    {
        var entries = new List<FileSystemEntry>();
        var scriptPath = Path.Combine(Path.GetTempPath(), $"fkfinder_trash_{Guid.NewGuid():N}.scpt");
        try
        {
            // Write AppleScript to temp file to avoid shell escaping issues
            File.WriteAllText(scriptPath, @"tell application ""Finder""
set output to """"
repeat with anItem in (get every item of trash)
try
set itemPath to POSIX path of (anItem as alias)
set output to output & itemPath & linefeed
end try
end repeat
return output
end tell");

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "/usr/bin/osascript",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };
            process.StartInfo.ArgumentList.Add(scriptPath);
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!process.WaitForExit(100))
            {
                if (ct.IsCancellationRequested || DateTime.UtcNow >= deadline)
                {
                    TryKillProcess(process);
                    ct.ThrowIfCancellationRequested();
                    return entries;
                }
            }

            _ = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                return entries;

            var output = outputTask.GetAwaiter().GetResult();

            var paths = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var itemPath in paths)
            {
                ct.ThrowIfCancellationRequested();
                // Remove trailing slash if present
                var cleanPath = itemPath.TrimEnd('/');
                if (string.IsNullOrEmpty(cleanPath)) continue;
                try
                {
                    if (Directory.Exists(cleanPath))
                    {
                        entries.Add(CreateEntryFromDirectoryInfo(new DirectoryInfo(cleanPath)));
                    }
                    else if (File.Exists(cleanPath))
                    {
                        entries.Add(CreateEntryFromFileInfo(new FileInfo(cleanPath)));
                    }
                    else
                    {
                        // File exists in trash but we can't stat it - create basic entry
                        var name = Path.GetFileName(cleanPath);
                        entries.Add(CreateInaccessibleEntry(cleanPath, name, isDirectory: false));
                    }
                }
                catch
                {
                    var name = Path.GetFileName(cleanPath);
                    entries.Add(CreateInaccessibleEntry(cleanPath, name, isDirectory: false));
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        finally
        {
            TryDeleteFile(scriptPath);
        }
        return entries;
    }

    public Task<FileSystemEntry?> GetEntryAsync(string path)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        return Task.Run(() =>
        {
            try
            {
                if (Directory.Exists(path))
                {
                    var dirInfo = new DirectoryInfo(path);
                    return CreateEntryFromDirectoryInfo(dirInfo);
                }
                else if (File.Exists(path))
                {
                    var fileInfo = new FileInfo(path);
                    return CreateEntryFromFileInfo(fileInfo);
                }
            }
            catch
            {
                // Ignore errors
            }

            return null;
        });
    }

    public Task<bool> ExistsAsync(string path)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        return Task.FromResult(Directory.Exists(path) || File.Exists(path));
    }

    public async Task<string> CreateFolderAsync(string parentPath, string name)
    {
        DirectoryAccess.Current.EnsureAccess(parentPath);
        return await Task.Run(() =>
        {
            var fullPath = Path.Combine(parentPath, name);
            Directory.CreateDirectory(fullPath);
            return fullPath;
        });
    }

    public Task<string> CreateFileAsync(string parentPath, string name)
        => CreateFileWithContentAsync(parentPath, name, []);

    public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        => Task.Run(() => { DirectoryAccess.Current.EnsureAccess(parentPath); return NewFileWriter.WriteAsync(Path.Combine(parentPath, name),
            (stream, token) => NewFileWriter.WriteContentAsync(stream, content, token), FileTaskContext.Current?.CancellationToken ?? default); });

    public Task<string?> TrashWithResultAsync(string path)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        return Task.Run(() => MacExplorer.Platforms.MacOS.MacSandboxNative.TrashWithResult(path));
    }

    public Task<IReadOnlyList<BatchTrashResult>> TrashManyAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<BatchTrashResult>>(() =>
        {
            if (paths.Count == 0) return [];
            cancellationToken.ThrowIfCancellationRequested();
            var checkedParents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in paths)
            {
                var parent = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(parent) && checkedParents.Add(parent))
                    DirectoryAccess.Current.EnsureAccess(parent);
            }
            var context = FileTaskContext.Current;
            var display = context?.Task.Request?.Operation;
            var hasBatch = context?.Batch != null;
            var doneBase = display?.DoneItems ?? 0;
            Action<int>? onProgress = display == null ? null : done => display.DoneItems = doneBase + done;
            try
            {
                var nativeResults = _trashMany(paths, cancellationToken, onProgress);
                var list = new List<BatchTrashResult>(paths.Count);
                for (var i = 0; i < paths.Count; i++)
                {
                    var r = nativeResults[i];
                    list.Add(new BatchTrashResult(paths[i], r.Destination, r.Error, r.ErrorCode, r.Skipped));
                }
                return list;
            }
            finally
            {
                if (display != null && hasBatch)
                    display.DoneItems = doneBase;
            }
        }, cancellationToken);

    public async Task DeleteAsync(string path, bool moveToTrash = true)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        if (moveToTrash)
        {
            await Task.Run(() => MacExplorer.Platforms.MacOS.MacSandboxNative.Trash(path));
            return;
        }

        await DeletePermanentlyAsync(path);
    }

    public Task DeletePermanentlyAsync(string path)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        var ct = FileTaskContext.Current?.CancellationToken ?? CancellationToken.None;
        return Task.Run(() => DeletePermanentlyCore(path, ct), ct);
    }

    private static void DeletePermanentlyCore(string path, CancellationToken ct)
    {
        if (OperatingSystem.IsMacOS())
        {
            var rc = MacExplorer.Platforms.MacOS.MacSandboxNative.RemoveTreeFast(path, ct);
            if (rc == 89 /* ECANCELED */)
                throw new OperationCanceledException(ct);
            if (rc is 13 /* EACCES */ or 1 /* EPERM */)
                throw FileOperationErrors.CreateAdminPermissionException(rc);
            if (rc != 0)
            {
                var cause = new System.ComponentModel.Win32Exception(rc);
                throw new IOException(cause.Message, cause);
            }
            return;
        }
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    public bool CanEmptyTrashDirectly => !OperatingSystem.IsMacOS()
        || (!DistributionChannel.IsAppStore && MacExplorer.Platforms.MacOS.MacSandboxNative.CanEmptyTrashDirectly(HomeDirectory));

    public async Task EmptyTrashAsync()
    {
        DistributionChannel.RequireWebsite("清空全局废纸篓");
        var context = FileTaskContext.Current;
        var display = context?.Task.Request?.Operation;
        var ct = context?.CancellationToken ?? CancellationToken.None;
        if (display != null)
        {
            display.FinderRunning = false;
            display.ByItems = true;
            display.Preparing = true;
        }
        if (context != null) context.Task.CanCancel = true;

        var (rc, failedCount) = await Task.Run(() =>
            MacExplorer.Platforms.MacOS.MacSandboxNative.EmptyTrashDirect(
                HomeDirectory, ct, (done, total) =>
                {
                    if (display == null) return;
                    display.Preparing = false;
                    display.TotalItems = total;
                    display.DoneItems = done;
                }), ct);

        if (rc == 89 /* ECANCELED */)
            throw new OperationCanceledException(ct);
        if (rc is 13 /* EACCES */ or 1 /* EPERM */)
            throw new FullDiskAccessRequiredException(new System.ComponentModel.Win32Exception(rc));
        if (rc != 0)
        {
            var cause = new System.ComponentModel.Win32Exception(rc);
            throw new IOException(cause.Message, cause);
        }
        if (failedCount > 0 && context != null)
            context.Warnings.Add(LocalizationText.Get("operation.empty_trash_partial", failedCount));
    }

    internal static bool IsAppleScriptUserCancelled(string? stderr)
        => !string.IsNullOrEmpty(stderr) && stderr.Contains("(-128)", StringComparison.Ordinal);

    private static async Task RunFinderScriptAsync(string script, params string[] arguments)
    {
        using var process = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "/usr/bin/osascript",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            }
        };
        process.StartInfo.ArgumentList.Add("-e");
        process.StartInfo.ArgumentList.Add(script);
        foreach (var argument in arguments)
            process.StartInfo.ArgumentList.Add(argument);

        process.Start();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var error = await errorTask;
        if (process.ExitCode != 0)
        {
            if (IsAppleScriptUserCancelled(error))
                throw new OperationCanceledException("Finder 操作已取消。");
            throw new IOException(string.IsNullOrWhiteSpace(error) ? "Finder 操作失败" : error.Trim());
        }
    }

    public async Task RenameAsync(string path, string newName)
    {
        DirectoryAccess.Current.EnsureAccess(path);
        await Task.Run(() =>
        {
            var parentPath = Path.GetDirectoryName(path) ?? "/";
            var newPath = Path.Combine(parentPath, newName);
            DirectoryAccess.Current.EnsureAccess(newPath);

            if (Directory.Exists(path))
                Directory.Move(path, newPath);
            else if (File.Exists(path))
                File.Move(path, newPath);
            else
                throw new FileNotFoundException("重命名的来源已不存在或不可访问。", path);
        });
    }

    public async Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false)
    {
        DirectoryAccess.Current.EnsureAccess(sourcePath);
        DirectoryAccess.Current.EnsureAccess(destinationDirectory);
        await Task.Run(() =>
        {
            var name = Path.GetFileName(sourcePath);
            var destinationPath = Path.Combine(destinationDirectory, name);
            if (PathsEqual(sourcePath, destinationPath))
                return;

            if (Directory.Exists(sourcePath))
            {
                if (Directory.Exists(destinationPath))
                {
                    if (!overwrite)
                        throw new IOException($"目标已存在，未移动来源：{destinationPath}");
                    MergeDirectory(sourcePath, destinationPath);
                    return;
                }

                if (File.Exists(destinationPath))
                    throw new IOException($"目标是文件，无法移入文件夹：{destinationPath}");

                Directory.Move(sourcePath, destinationPath);
            }
            else if (File.Exists(sourcePath))
            {
                File.Move(sourcePath, destinationPath, overwrite);
            }
            else
                throw new FileNotFoundException("移动的来源已不存在或不可访问。", sourcePath);
        });
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)),
                StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(first, second, StringComparison.Ordinal);
        }
    }

    private static void MergeDirectory(string sourceDir, string destDir)
    {
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var fileName = Path.GetFileName(file);
            var destFile = Path.Combine(destDir, fileName);
            // Do not delete the destination before attempting the replacement.
            File.Move(file, destFile, overwrite: true);
        }

        foreach (var dir in Directory.GetDirectories(sourceDir))
        {
            var dirName = Path.GetFileName(dir);
            var destSubDir = Path.Combine(destDir, dirName);
            if (Directory.Exists(destSubDir))
                MergeDirectory(dir, destSubDir);
            else
                Directory.Move(dir, destSubDir);
        }

        Directory.Delete(sourceDir);
    }

    public async Task CopyAsync(string sourcePath, string destinationDirectory)
    {
        DirectoryAccess.Current.EnsureAccess(sourcePath);
        DirectoryAccess.Current.EnsureAccess(destinationDirectory);
        await CopyWithProgressAsync(sourcePath, destinationDirectory);
    }

    public Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => LocalFileCopy.Copy(sourcePath, destinationDirectory, progress, ct), ct);

    public string GetParentPath(string path)
    {
        if (path == "/")
            return "/";

        var parent = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(parent) ? "/" : parent;
    }

    public string CombinePath(string directory, string name)
    {
        return Path.Combine(directory, name);
    }

    public IReadOnlyList<string> GetVolumes()
    {
        var volumes = new List<string> { "/" };
        try
        {
            var volumesDir = new DirectoryInfo("/Volumes");
            if (volumesDir.Exists)
            {
                foreach (var dir in volumesDir.EnumerateDirectories())
                {
                    try
                    {
                        volumes.Add(dir.FullName);
                    }
                    catch { }
                }
            }
        }
        catch { }

        return volumes;
    }

    // A factory that throws never returns a partially initialized entry. Expected
    // filesystem races are skipped consistently; permission failures get a placeholder.
    internal FileSystemEntry? CreateEntryForEnumeration(FileSystemInfo info, MacDirectoryPackages.Batch? packages = null)
    {
        try
        {
            return info is DirectoryInfo directory
                ? CreateEntryFromDirectoryInfo(directory, packages)
                : CreateEntryFromFileInfo((FileInfo)info);
        }
        catch (UnauthorizedAccessException)
        {
            return CreateInaccessibleEntry(info.FullName, info.Name, isDirectory: info is DirectoryInfo);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private FileSystemEntry CreateEntryFromDirectoryInfo(DirectoryInfo dir, MacDirectoryPackages.Batch? packages = null)
    {
        var ext = Path.GetExtension(dir.Name);
        return MacDirectoryPackages.Confirm(new FileSystemEntry
        {
            FullPath = dir.FullName,
            Name = dir.Name,
            IsDirectory = true,
            LastModified = dir.LastWriteTime,
            Created = dir.CreationTime,
            Extension = ext,
            IsHidden = dir.Name.StartsWith('.'),
            IsSymbolicLink = dir.Attributes.HasFlag(FileAttributes.ReparsePoint),
            IsReadable = true,
            IsWritable = !dir.Attributes.HasFlag(FileAttributes.ReadOnly),
            IconKey = FileIconResolver.ResolveBundleIconKey(ext),
            // Icons loaded lazily via ResolveAppIconsAsync
        }, packages);
    }

    public async Task ResolveAppIconsAsync(
        IEnumerable<FileSystemEntry> entries,
        Action? onBatchResolved = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var appEntries = entries.Where(e => e.IconUrl == null
            && (e.IsApplication || e.IconKey == "app-bundle" && e.DetailsIconSource.IconKey == "app-bundle")).ToList();
        if (appEntries.Count == 0) return;

        // Build mapping: appPath → cachedPngPath (skip already cached)
        var toExtract = new List<(FileSystemEntry entry, string appPath, string pngPath)>();
        foreach (var entry in appEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var appPath = entry.Package?.ApplicationPath ?? entry.FullPath;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"v2:{appPath}:{entry.LastModified.ToUniversalTime().Ticks}"))).Substring(0, 16).ToLowerInvariant();
            var cachedPngPath = Path.Combine(_iconCacheDir, $"{hash}.png");

            // Launch Services can briefly return a placeholder while an app is being
            // installed. Refresh cached icons so that placeholder is never permanent.
            if (File.Exists(cachedPngPath) && new FileInfo(cachedPngPath).Length > 0
                && File.GetLastWriteTimeUtc(cachedPngPath) > DateTime.UtcNow.AddDays(-1))
            {
                entry.IconUrl = cachedPngPath;
            }
            else
            {
                toExtract.Add((entry, appPath, cachedPngPath));
            }
        }

        // Notify for already-cached icons
        if (appEntries.Any(e => e.IconUrl != null))
            onBatchResolved?.Invoke();

        if (toExtract.Count == 0) return;

        // Publish icon updates in batches without launching an automation interpreter.
        const int batchSize = 20;
        for (int i = 0; i < toExtract.Count; i += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = toExtract.Skip(i).Take(batchSize).ToList();
            await Task.Run(() => ExtractIconsBatch(batch, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            foreach (var (entry, _, pngPath) in batch)
            {
                if (File.Exists(pngPath) && new FileInfo(pngPath).Length > 0)
                    entry.IconUrl = pngPath;
            }
            onBatchResolved?.Invoke();
        }
    }

    private void ExtractIconsBatch(
        List<(FileSystemEntry entry, string appPath, string pngPath)> batch,
        CancellationToken cancellationToken)
    {
        foreach (var (_, appPath, pngPath) in batch)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                DirectoryAccess.Current.EnsureAccess(appPath);
                var icon = MacExplorer.Platforms.MacOS.MacSandboxNative.ApplicationIcon(appPath, 128);
                if (icon == null) continue;
                var temporary = pngPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(temporary, Convert.FromBase64String(icon));
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(temporary, pngPath, overwrite: true);
                }
                finally { TryDeleteFile(temporary); }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { Debug.WriteLine($"App icon unavailable: {error.Message}"); }
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private sealed class BulkEnumState(
        string parentDir,
        MacDirectoryPackages.Batch packages,
        Action<FileSystemEntry> onEntry,
        CancellationToken ct)
    {
        public readonly string ParentDir = parentDir;
        public readonly MacDirectoryPackages.Batch Packages = packages;
        public readonly Action<FileSystemEntry> OnEntry = onEntry;
        public readonly CancellationToken Token = ct;
        public Exception? Error;
    }

    private const uint VDIR = 2;
    private const uint VLNK = 5;
    private const uint UF_HIDDEN = 0x00008000;
    private const uint UF_IMMUTABLE = 0x00000002;
    private const uint SF_DATALESS = 0x40000000;
    private const long UnixEpochTicks = 621355968000000000L;

    internal static DateTime FromUnixTimespecSafe(long seconds, long nanoseconds)
    {
        var totalTicks = (Int128)UnixEpochTicks
            + (Int128)seconds * TimeSpan.TicksPerSecond
            + (Int128)nanoseconds / 100;
        long clamped = totalTicks < DateTime.MinValue.Ticks
            ? DateTime.MinValue.Ticks
            : totalTicks > DateTime.MaxValue.Ticks
                ? DateTime.MaxValue.Ticks
                : (long)totalTicks;
        return new DateTime(clamped, DateTimeKind.Utc).ToLocalTime();
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe int OnBulkDirEntry(
        IntPtr namePtr,
        int nameLen,
        uint objType,
        uint bsdFlags,
        long size,
        long mtimeSec,
        long mtimeNsec,
        long ctimeSec,
        long ctimeNsec,
        IntPtr context)
    {
        BulkEnumState? state = null;
        try
        {
            state = (BulkEnumState)System.Runtime.InteropServices.GCHandle.FromIntPtr(context).Target!;
            if (state.Token.IsCancellationRequested) return 0;
            if (namePtr == IntPtr.Zero || nameLen <= 0) return 1;

            var name = System.Text.Encoding.UTF8.GetString((byte*)namePtr, nameLen);
            var isSymlink = objType == VLNK;
            var isDir = objType == VDIR;
            if (isSymlink)
            {
                var fullPath = state.ParentDir == "/" ? "/" + name : state.ParentDir + "/" + name;
                isDir = Directory.Exists(fullPath);
            }
            var isHidden = (bsdFlags & UF_HIDDEN) != 0 || (name.Length > 0 && name[0] == '.');
            var extMeta = ExtensionInternCache.ResolveFromName(name.AsSpan(), isDir);
            var extension = isDir && extMeta.Extension.Length == 0 && name.Length > 1 && name[0] == '.'
                ? Path.GetExtension(name)
                : extMeta.Extension;

            var mtime = FromUnixTimespecSafe(mtimeSec, mtimeNsec);
            var ctime = FromUnixTimespecSafe(ctimeSec, ctimeNsec);

            var entry = new FileSystemEntry
            {
                ParentDirectory = state.ParentDir,
                Name = name,
                IsDirectory = isDir,
                Size = isDir ? 0L : size,
                LastModified = mtime,
                Created = ctime,
                Extension = extension,
                IsHidden = isHidden,
                IsSymbolicLink = isSymlink,
                IsReadable = true,
                IsWritable = (bsdFlags & UF_IMMUTABLE) == 0,
                IsCloudOnly = !isDir && (bsdFlags & SF_DATALESS) != 0,
                Package = isDir ? DirectoryPackage.Folder : null,
                IconKey = isDir ? FileIconResolver.ResolveBundleIconKey(extension) : extMeta.FileIconKey
            };

            if (isDir)
                MacDirectoryPackages.Confirm(entry, state.Packages);

            state.OnEntry(entry);
            return state.Token.IsCancellationRequested ? 0 : 1;
        }
        catch (OperationCanceledException oce)
        {
            if (state != null) state.Error = oce;
            return 0;
        }
        catch (Exception ex)
        {
            if (state != null) state.Error = ex;
            return 0;
        }
    }

    private static unsafe bool TryEnumerateBulk(
        string directoryPath,
        MacDirectoryPackages.Batch packages,
        Action<FileSystemEntry> onEntry,
        CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        var normalized = directoryPath == "/" ? "/" : directoryPath.TrimEnd('/');
        var state = new BulkEnumState(normalized, packages, onEntry, ct);
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(state);
        try
        {
            var err = MacExplorer.Platforms.MacOS.MacSandboxNative.EnumerateDirBulk(normalized, &OnBulkDirEntry, System.Runtime.InteropServices.GCHandle.ToIntPtr(handle));
            if (state.Error is OperationCanceledException)
                ct.ThrowIfCancellationRequested();
            if (state.Error != null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(state.Error).Throw();
            if (err == 89 /* ECANCELED */) ct.ThrowIfCancellationRequested();
            return err == 0;
        }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
        finally
        {
            handle.Free();
        }
    }

    private FileSystemEntry CreateEntryFromFileInfo(FileInfo file)
    {
        var extMeta = ExtensionInternCache.ResolveFromName(file.Name.AsSpan(), isDirectory: false);
        var attrs = file.Attributes;
        return new FileSystemEntry
        {
            FullPath = file.FullName,
            Name = file.Name,
            IsDirectory = false,
            Size = file.Length,
            LastModified = file.LastWriteTime,
            Created = file.CreationTime,
            Extension = extMeta.Extension,
            IsHidden = file.Name.StartsWith('.'),
            IsSymbolicLink = (attrs & FileAttributes.ReparsePoint) != 0,
            IsReadable = true,
            IsWritable = (attrs & FileAttributes.ReadOnly) == 0,
            IsCloudOnly = IsLikelyCloudPath(file.FullName) && MacOS.MacSandboxNative.IsDataless(file.FullName),
            IconKey = extMeta.FileIconKey
        };
    }

    private static bool IsLikelyCloudPath(string path)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(path)) return false;
        var home = RuntimePaths.HomeDirectory;
        if (string.IsNullOrEmpty(home)) return false;
        return path.StartsWith(Path.Combine(home, "Library", "Mobile Documents"), StringComparison.Ordinal)
            || path.StartsWith(Path.Combine(home, "Desktop"), StringComparison.Ordinal)
            || path.StartsWith(Path.Combine(home, "Documents"), StringComparison.Ordinal);
    }

    private static FileSystemEntry CreateInaccessibleEntry(string fullPath, string name, bool isDirectory)
    {
        return new FileSystemEntry
        {
            FullPath = fullPath,
            Name = name,
            IsDirectory = isDirectory,
            IsReadable = false,
            Package = isDirectory ? DirectoryPackage.Folder : null,
            IconKey = isDirectory ? "folder" : "file-generic"
        };
    }

    private static string GetIconKeyForExtension(string extension)
    {
        return FileIconResolver.ResolveIconKey(extension);
    }

    public bool IsCrossVolume(string sourcePath, string destinationPath)
    {
        if (OperatingSystem.IsMacOS())
        {
            var directory = new DirectoryInfo(destinationPath);
            var resolvedDestination = directory.ResolveLinkTarget(true)?.FullName ?? destinationPath;
            var sourceIdentity = MacExplorer.Platforms.MacOS.MacSandboxNative.FileIdentity(sourcePath)?.Split(':')[0];
            var destinationIdentity = MacExplorer.Platforms.MacOS.MacSandboxNative.FileIdentity(resolvedDestination)?.Split(':')[0];
            if (sourceIdentity != null && destinationIdentity != null) return sourceIdentity != destinationIdentity;
        }
        return !string.Equals(GetVolumeRoot(sourcePath), GetVolumeRoot(destinationPath), StringComparison.Ordinal);
    }

    private static string GetVolumeRoot(string path)
    {
        // /Volumes/X/... → /Volumes/X
        if (path.StartsWith("/Volumes/", StringComparison.Ordinal))
        {
            var idx = path.IndexOf('/', "/Volumes/".Length);
            return idx < 0 ? path : path[..idx];
        }
        // Everything else is on the root volume
        return "/";
    }

    public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
        => Task.Run(() => LocalFileMove.Move(sourcePaths, destinationDirectory, progress, ct), ct);
}
