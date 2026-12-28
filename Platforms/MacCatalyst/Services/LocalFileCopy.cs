using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using MacExplorer.Models;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Win32.SafeHandles;

namespace MacExplorer.Platforms.MacCatalyst.Services;

internal static class LocalFileCopy
{
    private const long LargeFileThreshold = 4L * 1024 * 1024;
    private const int SmallFileBufferSize = 256 * 1024;
    private const int MinPipelineChunkSize = 512 * 1024;
    private const int InitialPipelineChunkSize = 1024 * 1024;
    private const int MaxPipelineChunkSize = 4 * 1024 * 1024;
    private const long SourceCheckIntervalMs = 250;

    private static readonly ConcurrentDictionary<ulong, bool> _exclusiveRenameDisabledDevs = new();

    // AsyncLocal test hook allowing unit tests on APFS to deterministically exercise non-RENAME_EXCL / non-clone paths in parallel safely.
    internal static readonly AsyncLocal<Func<string, MacSandboxNative.VolumeCopyCaps?>?> VolumeCapsOverrideForTests = new();

    private sealed class PartialCopy : IRetainedState
    {
        public required string Temporary;
        public required string WorkingPath;
        public bool DirectDestination;
        public long Offset;
        public bool Created;
        public bool Committed;
        public string? Identity;

        void IRetainedState.MeasureFields(RetainedStateSize size, int depth)
        {
            size.AddScalars(4, depth); // DirectDestination, Offset, Created, Committed
            size.Visit(Temporary, depth);
            size.Visit(WorkingPath, depth);
            size.Visit(Identity, depth);
        }
    }

    private sealed class OutputIdentity : IRetainedState
    {
        public FileIdentitySnapshot? Snapshot;

        void IRetainedState.MeasureFields(RetainedStateSize size, int depth) => size.Visit(Snapshot, depth);
    }

    internal static bool OwnsDirectory(FileTaskContext context, string source, string target)
        => context.IsDone("local-copy:" + source + ":" + target) && Directory.Exists(target) &&
            context.Recall<OutputIdentity>("local-output-identity:" + target)?.Snapshot is { } identity &&
            identity == FileIdentitySnapshot.Capture(target, false);

    internal sealed record CopyEntry(string Path, bool IsDirectory, string? LinkTarget, long Length, DateTime Modified, string? Identity, bool IsRuntimeFile = false);

    public static string Copy(string sourcePath, string destinationDirectory,
        IProgress<FileOperationProgress>? progress, CancellationToken ct)
    {
        MacExplorer.Services.DirectoryAccess.Current.EnsureAccess(sourcePath);
        MacExplorer.Services.DirectoryAccess.Current.EnsureAccess(destinationDirectory);
        sourcePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourcePath));
        destinationDirectory = Path.GetFullPath(destinationDirectory);
        var source = ReadEntry(sourcePath);
        if (source.IsRuntimeFile) throw new IOException($"不能复制进程通信文件：{sourcePath}");
        if (source.IsDirectory && source.LinkTarget == null)
        {
            var realSource = ResolveDirectory(sourcePath);
            var realDestination = ResolveDirectory(destinationDirectory);
            if (Platforms.Abstractions.PlatformPath.IsSameOrChild(realDestination, realSource))
                throw new IOException("不能将文件夹复制到它自身或其子文件夹中。");
        }

        var context = FileTaskContext.Current;
        var destinationPath = context?.ExactCopyTarget ?? context?.Remember("local-copy-output:" + sourcePath + ":" + destinationDirectory,
            () => GetDestinationPath(destinationDirectory, Path.GetFileName(sourcePath), source.IsDirectory))
            ?? GetDestinationPath(destinationDirectory, Path.GetFileName(sourcePath), source.IsDirectory);
        MacExplorer.Services.DirectoryAccess.Current.EnsureAccess(destinationPath);
        var entries = new List<CopyEntry>();
        var errors = new List<Exception>();
        var clock = Stopwatch.StartNew();
        long lastReport = -100;
        long completed = 0;
        long total = 0;
        var skipped = 0;

        void Report(string path, bool scanning = false, bool force = false)
        {
            if (context != null)
            {
                context.Task.BytesTransferred = completed; context.Task.TotalBytes = total;
                context.Task.BytesPerSecond = completed / Math.Max(.001, clock.Elapsed.TotalSeconds);
            }
            if (!force && clock.ElapsedMilliseconds - lastReport < 100) return;
            lastReport = clock.ElapsedMilliseconds;
            progress?.Report(new FileOperationProgress
            {
                Percentage = scanning || total == 0 ? 0 : Math.Min(99.9, completed * 100d / total),
                CurrentFile = scanning ? $"正在统计文件：{path}" : path,
                SkippedCount = skipped
            });
        }

        void RecordError(string path, Exception ex)
            => errors.Add(new IOException($"{path}: {ex.Message}", ex));

        void Scan(CopyEntry entry)
        {
            ct.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            if (entry.IsRuntimeFile)
            {
                skipped++;
                context?.ReportItem(entry.Path, null, FileTaskItemState.Skipped,
                    MacExplorer.Services.Impl.LocalizationText.Get("已跳过运行时通信文件。"));
                return;
            }
            entries.Add(entry);
            total += entry.Length + 1; // Empty files, directories and links also advance progress.
            Report(entry.Path, scanning: true);
            if (!entry.IsDirectory || entry.LinkTarget != null) return;
            try
            {
                var children = context?.Batch?.Sources.GetValueOrDefault(entry.Path)?.Children;
                foreach (var path in children?.Select(c => c.Entry.FullPath) ?? Directory.EnumerateFileSystemEntries(entry.Path))
                {
                    ct.ThrowIfCancellationRequested();
                    try { Scan(context?.Batch?.Sources.GetValueOrDefault(path)?.CopyMetadata ?? ReadEntry(path)); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        RecordError(path, ex);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordError(entry.Path, ex);
            }
        }

        Report(sourcePath, scanning: true, force: true);
        var manifest = context?.Remember("local-copy-manifest:" + sourcePath + ":" + destinationDirectory, () =>
        { Scan(source); return errors.Count == 0 ? entries.ToArray() : null; });
        // An incomplete scan must run again on retry; its missing children are not a manifest.
        if (manifest == null && entries.Count == 0) Scan(source);
        else if (manifest != null && entries.Count == 0) { entries.AddRange(manifest); total = entries.Sum(e => e.Length + 1); }
        if (context != null) context.Task.TotalItems = entries.Count;

        var destCaps = ResolveVolumeCaps(destinationDirectory);

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            var destination = entry.Path == sourcePath
                ? destinationPath
                : Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, entry.Path));
            var before = completed;
            if (context?.IsDone("local-copy:" + entry.Path + ":" + destination) == true)
            {
                if (context.Remember("local-output-identity:" + destination, () => new OutputIdentity
                    { Snapshot = FileIdentitySnapshot.Capture(destination, false) }).Snapshot
                    != FileIdentitySnapshot.Capture(destination, false))
                    throw new IOException(MacExplorer.Services.Impl.LocalizationText.Get("暂存文件已变化，无法继续。"));
                completed += entry.Length + 1; continue;
            }
            try
            {
                if (entry.LinkTarget != null)
                {
                    // Preserve relative, dangling and cyclic links without reading their targets.
                    if (entry.IsDirectory) Directory.CreateSymbolicLink(destination, entry.LinkTarget);
                    else File.CreateSymbolicLink(destination, entry.LinkTarget);
                }
                else if (entry.IsDirectory)
                {
                    if (context?.ExactCopyTarget != null && OperatingSystem.IsMacOS())
                    {
                        if (Mkdir(destination, 0x1ff) != 0) throw new IOException(destination,
                            new Win32Exception(Marshal.GetLastPInvokeError()));
                    }
                    else Directory.CreateDirectory(destination);
                }
                else
                {
                    var useDirectDestination = !destCaps.SupportsExclusiveRename
                        || _exclusiveRenameDisabledDevs.ContainsKey(destCaps.DeviceId);
                    var state = context?.Remember("local-file:" + destination, () =>
                    {
                        var temp = GetTemporaryPath(destination, context.Task.Id);
                        return new PartialCopy
                        {
                            Temporary = temp,
                            WorkingPath = useDirectDestination ? destination : temp,
                            DirectDestination = useDirectDestination
                        };
                    }) ?? new PartialCopy
                    {
                        Temporary = GetTemporaryPath(destination, Guid.NewGuid().ToString("N")),
                        WorkingPath = useDirectDestination ? destination : GetTemporaryPath(destination, Guid.NewGuid().ToString("N")),
                        DirectDestination = useDirectDestination
                    };
                    if (!state.DirectDestination && state.WorkingPath != state.Temporary)
                        state.WorkingPath = state.Temporary;

                    context?.RegisterCleanup("local-file:" + destination, () =>
                    {
                        if (state.Created && !state.Committed && state.Identity != null && File.Exists(state.WorkingPath)
                            && FileIdentitySnapshot.Capture(state.WorkingPath, false)?.Identity == state.Identity)
                            File.Delete(state.WorkingPath);
                    });

                    var metadataAlreadyCopied = false;
                    if (!state.Committed)
                    {
                        if (ReadEntry(entry.Path) != entry) throw new IOException(MacExplorer.Services.Impl.LocalizationText.Get("源项目已变化，请重新创建任务。"));

                        if (TryCloneSameVolume(entry, state, destination, destCaps, ct))
                        {
                            metadataAlreadyCopied = true;
                        }
                        else
                        {
                            CopyRegularFile(entry, state, destination, destCaps, context, clock,
                                bytesAdded =>
                                {
                                    completed += bytesAdded;
                                    var inFlightReported = entry.Length > 0
                                        ? Math.Min(state.Offset, entry.Length - 1)
                                        : 0;
                                    context?.Batch?.ReportBytes(entry.Path, inFlightReported);
                                    if (context != null) context.Task.CurrentFile = entry.Path;
                                    Report(entry.Path);
                                }, ct);
                        }
                    }

                    if (!metadataAlreadyCopied) CopyMetadata(entry.Path, destination, isDirectory: false);
                    context?.Batch?.ReportBytes(entry.Path, entry.Length);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                context?.ReportItem(entry.Path, destination, FileTaskItemState.Failed, ex.Message);
                RecordError(entry.Path, ex);
                completed = before + entry.Length + 1;
                continue;
            }
            context?.Remember("local-output-identity:" + destination, () => new OutputIdentity
            { Snapshot = FileIdentitySnapshot.Capture(destination, false) });
            context?.MarkDone("local-copy:" + entry.Path + ":" + destination);
            context?.ReportItem(entry.Path, destination, FileTaskItemState.Completed);
            completed = before + entry.Length + 1;
            if (completed < total) Report(entry.Path);
        }

        // Leave failed copies writable so a retry can populate the remaining children.
        var directories = errors.Count == 0
            ? entries.AsEnumerable().Reverse().Where(e => e.IsDirectory && e.LinkTarget == null)
            : [];
        foreach (var entry in directories)
        {
            ct.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            var destination = entry.Path == sourcePath ? destinationPath
                : Path.Combine(destinationPath, Path.GetRelativePath(sourcePath, entry.Path));
            try
            {
                var identity = context?.Remember("local-output-identity:" + destination, () => new OutputIdentity
                { Snapshot = FileIdentitySnapshot.Capture(destination, false) });
                if (identity != null && identity.Snapshot != FileIdentitySnapshot.Capture(destination, false))
                    throw new IOException(MacExplorer.Services.Impl.LocalizationText.Get("暂存文件已变化，无法继续。"));
                CopyMetadata(entry.Path, destination, isDirectory: true);
                // copyfile also restores birth time, which is part of the native identity.
                if (identity != null) identity.Snapshot = FileIdentitySnapshot.Capture(destination, false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecordError(entry.Path, ex);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (errors.Count > 0)
            throw new AggregateException($"复制未完整完成，{errors.Count} 项失败。目标中保留了已复制的文件。", errors);
        progress?.Report(new FileOperationProgress { Percentage = 100, CurrentFile = sourcePath, SkippedCount = skipped });
        return destinationPath;
    }

    private static bool TryCloneSameVolume(CopyEntry entry, PartialCopy state, string destination,
        MacSandboxNative.VolumeCopyCaps destCaps, CancellationToken ct)
    {
        if (!OperatingSystem.IsMacOS() || state.Created || state.DirectDestination || !destCaps.SupportsClone)
            return false;
        if (!TryParseDeviceId(entry.Identity, out var srcDev) || srcDev != destCaps.DeviceId)
            return false;

        ct.ThrowIfCancellationRequested();
        var rc = MacSandboxNative.CloneFileNoFollow(entry.Path, state.Temporary);
        if (rc == 17 /* EEXIST */)
            throw new IOException(state.Temporary, new Win32Exception(rc));
        if (rc != 0)
            return false;

        state.Created = true;
        state.Identity = FileIdentitySnapshot.Capture(state.Temporary, false)?.Identity;
        state.Offset = entry.Length;
        try
        {
            if (ReadEntry(entry.Path) != entry)
                throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));
            FileTaskContext.Checkpoint();
            if (!NewFileWriter.TryPublish(state.Temporary, destination))
                throw new IOException(LocalizationText.Get("conflict.changed"));
            state.Committed = true;
            DeleteIfOwned(state.Temporary, state.Identity);
            return true;
        }
        catch
        {
            if (!state.Committed) DeleteIfOwned(state.Temporary, state.Identity);
            throw;
        }
    }

    private static void CopyRegularFile(CopyEntry entry, PartialCopy state, string destination,
        MacSandboxNative.VolumeCopyCaps destCaps, FileTaskContext? context, Stopwatch clock,
        Action<long> onBytesCopied, CancellationToken ct)
    {
        var workingPath = state.WorkingPath;
#if WINDOWS
        if (OperatingSystem.IsWindows() && !state.Created && state.Offset == 0 && entry.Length >= LargeFileThreshold)
        {
            if (Platforms.Windows.Native.WindowsFileSystemNative.TryCopyFile2(
                entry.Path, workingPath, entry.Length, bytes =>
                {
                    var delta = bytes - state.Offset;
                    state.Offset = bytes;
                    if (delta > 0) onBytesCopied(delta);
                }, ct))
            {
                state.Created = true;
                state.Offset = entry.Length;
                state.Identity = FileIdentitySnapshot.Capture(workingPath, false)?.Identity;
                if (ReadEntry(entry.Path) != entry)
                {
                    DeleteIfOwned(workingPath, state.Identity);
                    throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));
                }
                FileTaskContext.Checkpoint();
                if (state.DirectDestination)
                {
                    state.Committed = true;
                    return;
                }
                PublishStagedFile(state.Temporary, destination, destCaps.DeviceId, ct);
                state.Committed = true;
                DeleteIfOwned(state.Temporary, state.Identity);
                return;
            }
        }
#endif
        using var input = OperatingSystem.IsMacOS()
            ? new FileStream(MacSandboxNative.OpenCopyInput(entry.Path), FileAccess.Read, bufferSize: 0)
            : new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        MacSandboxNative.FileStatSnapshot initialStat = default;
        var hasInitialStat = OperatingSystem.IsMacOS()
            && MacSandboxNative.TryGetFileStat(input.SafeFileHandle, out initialStat);
        if (hasInitialStat && initialStat.Size != entry.Length)
            throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));

        FileStream output;
        try
        {
            // Open directly via POSIX open(2) on macOS to enforce atomic O_CREAT|O_EXCL without
            // .NET FileStream's advisory flock() (even LOCK_SH halves macOS FSKit exFAT speed).
            output = OperatingSystem.IsMacOS()
                ? new FileStream(MacSandboxNative.OpenCopyOutput(workingPath, createNew: !state.Created), FileAccess.ReadWrite, bufferSize: 0)
                : new FileStream(workingPath, state.Created ? FileMode.Open : FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, bufferSize: 0);
        }
        catch (IOException) when (state.DirectDestination && !state.Created
            && (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget != null))
        {
            throw new IOException(LocalizationText.Get("conflict.changed"));
        }

        var verified = false;
        var cancelled = false;
        using (output)
        {
            try
            {
                state.Created = true;
                var handleIdentity = CaptureTemporaryIdentity(output, workingPath);
                state.Identity ??= handleIdentity;
                if (handleIdentity != state.Identity
                    || FileIdentitySnapshot.Capture(workingPath, false)?.Identity != state.Identity)
                    throw new IOException(LocalizationText.Get("暂存文件已变化，无法继续。"));
                if (output.Length != state.Offset)
                    throw new IOException(LocalizationText.Get("暂存文件已变化，无法继续。"));
                verified = true;

                if (state.Offset > 0)
                {
                    VerifyResumedPrefix(input.SafeFileHandle, output.SafeFileHandle, state.Offset, ct);
                    onBytesCopied(state.Offset);
                }

                var remaining = entry.Length - state.Offset;
                if (remaining > 0)
                {
                    var isLarge = remaining >= LargeFileThreshold;
                    if (OperatingSystem.IsMacOS() && isLarge && state.Offset == 0)
                    {
                        CopyLargeFileNative(input.SafeFileHandle, output.SafeFileHandle, entry, state,
                            hasInitialStat ? initialStat : null, clock, onBytesCopied, ct);
                    }
                    else if (isLarge)
                    {
                        if (OperatingSystem.IsMacOS())
                        {
                            MacSandboxNative.ConfigureCopyHandles(input.SafeFileHandle, output.SafeFileHandle,
                                entry.Length, useNoCache: true, preallocate: false);
                        }
                        CopyLargeFilePipelined(input.SafeFileHandle, output.SafeFileHandle, entry, state,
                            hasInitialStat ? initialStat : null, clock, onBytesCopied, ct);
                    }
                    else
                    {
                        if (OperatingSystem.IsMacOS())
                        {
                            MacSandboxNative.ConfigureCopyHandles(input.SafeFileHandle, output.SafeFileHandle,
                                entry.Length, useNoCache: false, preallocate: false);
                        }
                        CopySmallFile(input.SafeFileHandle, output.SafeFileHandle, entry, state,
                            hasInitialStat ? initialStat : null, clock, onBytesCopied, ct);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                // Never flush buffered data to a slow external disk when cancelling; compare live
                // handle identity with path before unlinking (exFAT inode-safe) and drop immediately.
                var liveIdentity = CaptureTemporaryIdentity(output, workingPath);
                if (liveIdentity != null && FileIdentitySnapshot.Capture(workingPath, false)?.Identity == liveIdentity)
                {
                    try { File.Delete(workingPath); } catch (IOException) { }
                    state.Identity = null;
                }
                output.Dispose();
                context?.Cleanup();
                throw;
            }
            finally
            {
                if (!cancelled && verified && !output.SafeFileHandle.IsClosed)
                    RefreshTemporaryIdentity(output, state);
            }
        }

        if (ReadEntry(entry.Path) != entry)
        {
            if (state.DirectDestination) DeleteIfOwned(workingPath, state.Identity);
            throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));
        }

        FileTaskContext.Checkpoint();

        if (state.DirectDestination)
        {
            state.Committed = true;
            return;
        }

        PublishStagedFile(state.Temporary, destination, destCaps.DeviceId, ct);
        state.Committed = true;
        DeleteIfOwned(state.Temporary, state.Identity);
    }

    private static void VerifyResumedPrefix(SafeFileHandle input, SafeFileHandle output, long prefixLength, CancellationToken ct)
    {
        const int chunkLen = 1024 * 1024;
        var left = ArrayPool<byte>.Shared.Rent(chunkLen);
        var right = ArrayPool<byte>.Shared.Rent(chunkLen);
        try
        {
            long offset = 0;
            while (offset < prefixLength)
            {
                ct.ThrowIfCancellationRequested();
                FileTaskContext.Checkpoint();
                var count = (int)Math.Min(chunkLen, prefixLength - offset);
                ReadFully(input, left.AsSpan(0, count), offset);
                ReadFully(output, right.AsSpan(0, count), offset);
                if (!left.AsSpan(0, count).SequenceEqual(right.AsSpan(0, count)))
                    throw new IOException(LocalizationText.Get("暂存文件已变化，无法继续。"));
                offset += count;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(left);
            ArrayPool<byte>.Shared.Return(right);
        }
    }

    private static void CopyLargeFileNative(SafeFileHandle input, SafeFileHandle output, CopyEntry entry,
        PartialCopy state, MacSandboxNative.FileStatSnapshot? initialStat, Stopwatch clock,
        Action<long> onBytesCopied, CancellationToken ct)
    {
        var lastSourceCheck = clock.ElapsedMilliseconds;
        ct.ThrowIfCancellationRequested();
        FileTaskContext.Checkpoint();

        var rc = MacSandboxNative.CopyFileDataNative(input, output, entry.Length, useNoCache: true, copied =>
        {
            ct.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            CheckSourceThrottled(input, entry, initialStat, clock, ref lastSourceCheck);
            var clamped = Math.Min(copied, entry.Length);
            var delta = clamped - state.Offset;
            if (delta > 0)
            {
                state.Offset = clamped;
                onBytesCopied(delta);
            }
        }, out var finalCopied, out var callbackException);

        var clampedFinal = Math.Min(finalCopied, entry.Length);
        if (clampedFinal > state.Offset)
        {
            var delta = clampedFinal - state.Offset;
            state.Offset = clampedFinal;
            onBytesCopied(delta);
        }

        if (callbackException != null)
            ExceptionDispatchInfo.Capture(callbackException).Throw();
        if (rc == 89 /* ECANCELED */)
            throw new OperationCanceledException(ct);
        if (rc != 0)
            throw new IOException($"无法复制文件：{entry.Path}", new Win32Exception(rc));
    }

    private static void CopySmallFile(SafeFileHandle input, SafeFileHandle output, CopyEntry entry,
        PartialCopy state, MacSandboxNative.FileStatSnapshot? initialStat, Stopwatch clock,
        Action<long> onBytesCopied, CancellationToken ct)
    {
        var bufferSize = (int)Math.Min(SmallFileBufferSize, Math.Max(4096L, entry.Length - state.Offset));
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        var lastSourceCheck = clock.ElapsedMilliseconds;
        try
        {
            long offset = state.Offset;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                FileTaskContext.Checkpoint();
                var read = RandomAccess.Read(input, buffer.AsSpan(0, bufferSize), offset);
                if (read == 0) break;
                CheckSourceThrottled(input, entry, initialStat, clock, ref lastSourceCheck);
                RandomAccess.Write(output, buffer.AsSpan(0, read), offset);
                offset += read;
                state.Offset = offset;
                onBytesCopied(read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyLargeFilePipelined(SafeFileHandle input, SafeFileHandle output, CopyEntry entry,
        PartialCopy state, MacSandboxNative.FileStatSnapshot? initialStat, Stopwatch clock,
        Action<long> onBytesCopied, CancellationToken ct)
    {
        var writeBuf = ArrayPool<byte>.Shared.Rent(MaxPipelineChunkSize);
        var readBuf = ArrayPool<byte>.Shared.Rent(MaxPipelineChunkSize);
        Task<int>? pendingRead = null;
        var currentChunkSize = InitialPipelineChunkSize;
        var lastSourceCheck = clock.ElapsedMilliseconds;
        try
        {
            long writeOffset = state.Offset;
            long readOffset = state.Offset;
            ct.ThrowIfCancellationRequested();
            FileTaskContext.Checkpoint();
            var bytesReady = ReadUpTo(input, writeBuf, readOffset, currentChunkSize);
            readOffset += bytesReady;

            while (bytesReady > 0)
            {
                ct.ThrowIfCancellationRequested();
                FileTaskContext.Checkpoint();

                var nextChunkSize = currentChunkSize;
                if (readOffset < entry.Length && !ct.IsCancellationRequested)
                {
                    var prefetchBuf = readBuf;
                    var prefetchOffset = readOffset;
                    var prefetchSize = nextChunkSize;
                    pendingRead = Task.Run(() => ReadUpTo(input, prefetchBuf, prefetchOffset, prefetchSize));
                }

                CheckSourceThrottled(input, entry, initialStat, clock, ref lastSourceCheck);

                var writeStart = Stopwatch.GetTimestamp();
                RandomAccess.Write(output, writeBuf.AsSpan(0, bytesReady), writeOffset);
                var writeMs = Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds;

                writeOffset += bytesReady;
                state.Offset = writeOffset;
                onBytesCopied(bytesReady);

                // Scale chunk size up for fast NVMe/USB3 drives and down for slow USB sticks
                // so cancellation and pause remain responsive under ~150 ms.
                if (writeMs < 40 && currentChunkSize < MaxPipelineChunkSize)
                    currentChunkSize = Math.Min(MaxPipelineChunkSize, currentChunkSize * 2);
                else if (writeMs > 150 && currentChunkSize > MinPipelineChunkSize)
                    currentChunkSize = Math.Max(MinPipelineChunkSize, currentChunkSize / 2);

                if (pendingRead == null) break;
                bytesReady = pendingRead.GetAwaiter().GetResult();
                pendingRead = null;
                readOffset += bytesReady;
                (writeBuf, readBuf) = (readBuf, writeBuf);
            }
        }
        finally
        {
            if (pendingRead != null)
            {
                try { pendingRead.GetAwaiter().GetResult(); }
                catch { /* Await prefetch completion before returning pooled buffers or closing handle. */ }
            }
            ArrayPool<byte>.Shared.Return(writeBuf);
            ArrayPool<byte>.Shared.Return(readBuf);
        }
    }

    private static int ReadUpTo(SafeFileHandle handle, byte[] buffer, long offset, int count)
    {
        var total = 0;
        while (total < count)
        {
            var n = RandomAccess.Read(handle, buffer.AsSpan(total, count - total), offset + total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static void ReadFully(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var n = RandomAccess.Read(handle, destination[total..], offset + total);
            if (n == 0) throw new EndOfStreamException();
            total += n;
        }
    }

    private static void CheckSourceThrottled(SafeFileHandle input, CopyEntry entry,
        MacSandboxNative.FileStatSnapshot? initialStat, Stopwatch clock, ref long lastCheckMs)
    {
        var now = clock.ElapsedMilliseconds;
        if (now - lastCheckMs < SourceCheckIntervalMs) return;
        lastCheckMs = now;
        if (initialStat is { } expected && OperatingSystem.IsMacOS())
        {
            if (!MacSandboxNative.TryGetFileStat(input, out var current) || current != expected)
                throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));
            return;
        }
        if (ReadEntry(entry.Path) != entry)
            throw new IOException(LocalizationText.Get("源项目已变化，请重新创建任务。"));
    }

    private static void PublishStagedFile(string staging, string destination, ulong deviceId, CancellationToken ct)
    {
        try
        {
            if (!NewFileWriter.TryPublish(staging, destination))
                throw new IOException(LocalizationText.Get("conflict.changed"));
        }
        catch (IOException ex) when (OperatingSystem.IsMacOS()
            && ex.InnerException is Win32Exception { NativeErrorCode: var code }
            && NewFileWriter.IsExclusiveRenameUnsupported(code))
        {
            if (deviceId != 0) _exclusiveRenameDisabledDevs[deviceId] = true;
            if (!NewFileWriter.TryPublishFileAsync(staging, destination, ct).GetAwaiter().GetResult())
                throw new IOException(LocalizationText.Get("conflict.changed"));
        }
    }

    private static void DeleteIfOwned(string path, string? identity)
    {
        if (identity != null && FileIdentitySnapshot.Capture(path, false)?.Identity == identity && File.Exists(path))
        {
            if (OperatingSystem.IsWindows())
            {
                var attrs = File.GetAttributes(path);
                if (attrs.HasFlag(FileAttributes.ReadOnly) && !attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    var writable = attrs & ~FileAttributes.ReadOnly;
                    File.SetAttributes(path, writable == 0 ? FileAttributes.Normal : writable);
                }
            }
            File.Delete(path);
        }
    }

    private static MacSandboxNative.VolumeCopyCaps ResolveVolumeCaps(string directory)
    {
        if (VolumeCapsOverrideForTests.Value?.Invoke(directory) is { } overridden)
            return overridden;
        if (OperatingSystem.IsMacOS() && MacSandboxNative.TryGetVolumeCopyCaps(directory, out var caps))
        {
            return caps with
            {
                SupportsExclusiveRename = caps.SupportsExclusiveRename && !_exclusiveRenameDisabledDevs.ContainsKey(caps.DeviceId)
            };
        }
        return new MacSandboxNative.VolumeCopyCaps(0, SupportsExclusiveRename: true, SupportsClone: false);
    }

    private static bool TryParseDeviceId(string? identity, out ulong deviceId)
    {
        deviceId = 0;
        if (string.IsNullOrEmpty(identity)) return false;
        var sep = identity.IndexOf(':');
        return sep > 0 && ulong.TryParse(identity.AsSpan(0, sep), out deviceId);
    }

    private static string? CaptureTemporaryIdentity(FileStream output, string path)
        => OperatingSystem.IsMacOS()
            ? MacSandboxNative.FileIdentity(output.SafeFileHandle)
            : FileIdentitySnapshot.Capture(path, false)?.Identity;

    private static void RefreshTemporaryIdentity(FileStream output, PartialCopy state)
    {
        if (!OperatingSystem.IsMacOS() || output.SafeFileHandle.IsClosed) return;
        // exFAT can replace an empty file's temporary inode number once bytes are written.
        if (MacSandboxNative.FileIdentity(output.SafeFileHandle) is { } identity) state.Identity = identity;
    }

    private static string GetTemporaryPath(string destination, string id)
    {
        var name = Path.GetFileName(destination) + "." + id + ".fkfinder-tmp";
        if (System.Text.Encoding.UTF8.GetByteCount(name) > 255)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(destination));
            name = ".fkfinder-" + Convert.ToHexString(hash.AsSpan(0, 16)) + "." + id + ".fkfinder-tmp";
        }
        return Path.Combine(Path.GetDirectoryName(destination)!, name);
    }

    internal static CopyEntry ReadEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        var isDirectory = attributes.HasFlag(FileAttributes.Directory);
        FileSystemInfo info = isDirectory ? new DirectoryInfo(path) : new FileInfo(path);
        var target = info.LinkTarget;
        if (!isDirectory && target == null && OperatingSystem.IsMacOS())
        {
            var error = MacSandboxNative.ReadNoFollowFileType(path, out var type);
            if (error != 0)
                throw new IOException($"无法读取文件类型：{path}", new Win32Exception(error));
            if (type is 0xc000 or 0x1000) // Unix socket / FIFO: process endpoints, not stored file data.
                return new CopyEntry(path, false, null, 0, info.LastWriteTimeUtc, FileIdentitySnapshot.Capture(path, false)?.Identity, IsRuntimeFile: true);
            if (type != 0x8000)
                throw new IOException($"不支持复制此特殊文件：{path}");
        }
        return new CopyEntry(path, isDirectory, target,
            isDirectory || target != null ? 0 : ((FileInfo)info).Length, info.LastWriteTimeUtc, FileIdentitySnapshot.Capture(path, false)?.Identity);
    }

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int Mkdir(string path, uint mode);

    private static void CopyMetadata(string source, string destination, bool isDirectory)
    {
        if (OperatingSystem.IsMacOS())
        {
            // COPYFILE_METADATA | COPYFILE_NOFOLLOW: preserve timestamps, modes,
            // ACLs and extended attributes (including Finder tags).
            if (CopyFileMetadata(source, destination, IntPtr.Zero, 0x000c0007) != 0)
                throw new IOException($"无法复制文件属性：{source}", new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        if (isDirectory)
            Directory.SetLastWriteTimeUtc(destination, Directory.GetLastWriteTimeUtc(source));
        else
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(destination, File.GetUnixFileMode(source));
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "copyfile", SetLastError = true)]
    private static extern int CopyFileMetadata(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, IntPtr state, uint flags);

    private static string ResolveDirectory(string path, int linkDepth = 0)
    {
        if (linkDepth > 40) throw new IOException($"目录符号链接层级过深：{path}");
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var directory = new DirectoryInfo(Path.Combine(current, part));
            var target = directory.ResolveLinkTarget(true);
            current = target == null ? directory.FullName : ResolveDirectory(target.FullName, linkDepth + 1);
        }
        return Path.TrimEndingDirectorySeparator(current);
    }

    private static string GetDestinationPath(string directory, string name, bool isDirectory)
    {
        var path = Path.Combine(directory, name);
        var extension = isDirectory ? "" : Path.GetExtension(name);
        var stem = extension.Length == 0 ? name : name[..^extension.Length];
        for (var index = 1; File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget != null; index++)
            path = Path.Combine(directory, $"{stem} 副本{(index == 1 ? "" : $" {index}")}{extension}");
        return path;
    }
}
