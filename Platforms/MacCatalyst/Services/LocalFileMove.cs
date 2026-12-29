using System.Buffers;
using System.Diagnostics;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.MacCatalyst.Services;

/// <summary>Publish one complete item at a time; never roll back a user-owned destination.</summary>
internal static class LocalFileMove
{
    public static void Move(IReadOnlyList<string> sourcePaths, string destinationDirectory,
        IProgress<FileOperationProgress>? progress, CancellationToken ct)
    {
        MacExplorer.Services.DirectoryAccess.Current.EnsureAccess(destinationDirectory);
        foreach (var path in sourcePaths) MacExplorer.Services.DirectoryAccess.Current.EnsureAccess(path);
        ct.ThrowIfCancellationRequested();
        var sources = sourcePaths.Select(path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)))
            .Distinct(StringComparer.Ordinal).ToArray();
        var directory = Path.GetFullPath(destinationDirectory);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException(directory);

        for (var index = 0; index < sources.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var source = sources[index];
            var destination = Path.Combine(directory, Path.GetFileName(source));
            if (source == destination) continue;
            // Read attributes rather than interpreting Exists(false) as a successful move.
            var attributes = File.GetAttributes(source);
            if (File.Exists(destination) || Directory.Exists(destination) || new FileInfo(destination).LinkTarget != null)
                throw new IOException($"移动目标已存在：{destination}。跨卷移动不会合并或覆盖已有内容。");

            var staging = Path.Combine(directory, $".MacExplorer-move-{Guid.NewGuid():N}.fkfinder-tmp");
            Directory.CreateDirectory(staging);
            try
            {
                var skipped = 0;
                var itemIndex = index;
                var relay = new MoveProgress(p =>
                {
                    skipped = p.SkippedCount;
                    progress?.Report(new FileOperationProgress
                    {
                        Percentage = (itemIndex * 100d + Math.Clamp(p.Percentage, 0, 99.9)) / sources.Length,
                        CurrentFile = p.CurrentFile,
                        SkippedCount = skipped
                    });
                });
                // Reuse link-aware copying and metadata preservation instead of a
                // second recursive walker that follows links or hides read failures.
                var staged = LocalFileCopy.Copy(source, staging, relay, ct, out var copied);
                if (skipped > 0)
                    throw new IOException($"源目录含有 {skipped} 个无法搬移的运行时通信文件；未删除来源，请停止相关程序后重试。");
                ct.ThrowIfCancellationRequested();
                // Reject an already stale tree before publishing anything. A later addition
                // is protected by the non-recursive directory removals below.
                foreach (var entry in copied)
                {
                    ct.ThrowIfCancellationRequested();
                    if (LocalFileCopy.ReadEntry(entry.Path) != entry) throw Changed();
                }
                ct.ThrowIfCancellationRequested();
                if (!NewFileWriter.TryPublish(staged, destination, attributes.HasFlag(FileAttributes.Directory)))
                    throw new IOException($"移动期间目标名称被占用：{destination}。来源文件未删除。");

                // Finish this committed item even if cancellation arrives after the
                // rename. Later items still honor cancellation. A delete failure
                // leaves the complete destination in place; there is no rollback.
                for (var i = copied.Count - 1; i >= 0; i--)
                {
                    var entry = copied[i];
                    var target = entry.Path == source ? destination
                        : Path.Combine(destination, Path.GetRelativePath(source, entry.Path));
                    var current = LocalFileCopy.ReadEntry(entry.Path);
                    var output = LocalFileCopy.ReadEntry(target);
                    if (current.Identity != entry.Identity || current.IsDirectory != entry.IsDirectory ||
                        current.LinkTarget != entry.LinkTarget || output.IsDirectory != entry.IsDirectory ||
                        output.LinkTarget != entry.LinkTarget || output.IsRuntimeFile)
                        throw Changed();
                    if (!entry.IsDirectory && entry.LinkTarget == null)
                    {
                        if (current != entry || output.Length != entry.Length) throw Changed();
                        using (var left = File.OpenRead(entry.Path))
                        using (var right = File.OpenRead(target))
                            VerifyContentsAsync(left, right, entry.Length).GetAwaiter().GetResult();
                        if (LocalFileCopy.ReadEntry(entry.Path) != entry || LocalFileCopy.ReadEntry(target) != output)
                            throw Changed();
                    }
                    DeleteEntry(entry.Path, entry.IsDirectory, entry.LinkTarget != null);
                }
                progress?.Report(new FileOperationProgress
                {
                    Percentage = (index + 1) * 100d / sources.Length,
                    CurrentFile = source
                });
            }
            finally
            {
                // Only this invocation's private staging directory is ours to remove.
                // Never delete destination, including after cancellation or a partial batch.
                try { Directory.Delete(staging, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Debug.WriteLine($"清理移动暂存失败：{staging}: {ex}"); }
            }
        }
    }

    private static IOException Changed() => new(LocalizationText.Get("源项目已变化，请重新创建任务。"));

    internal static void DeleteEntry(string path, bool directory, bool link)
    {
        if (OperatingSystem.IsWindows() && !link)
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                var writable = attributes & ~FileAttributes.ReadOnly;
                File.SetAttributes(path, writable == 0 ? FileAttributes.Normal : writable);
            }
        }
        if (directory && (!link || OperatingSystem.IsWindows())) Directory.Delete(path, recursive: false);
        else File.Delete(path);
    }

    internal static async ValueTask VerifyContentsAsync(Stream source, Stream output, long size, FileTaskContext? context = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(256 * 1024);
        try
        {
            while (size > 0)
            {
                if (context != null) await context.CheckpointAsync().ConfigureAwait(false);
                var count = (int)Math.Min(size, buffer.Length / 2);
                var left = buffer.AsSpan(0, count);
                var right = buffer.AsSpan(count, count);
                source.ReadExactly(left);
                output.ReadExactly(right);
                if (!left.SequenceEqual(right)) throw Changed();
                size -= count;
            }
            if (source.ReadByte() != -1 || output.ReadByte() != -1) throw Changed();
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private sealed class MoveProgress(Action<FileOperationProgress> report) : IProgress<FileOperationProgress>
    {
        // Synchronous: skipped-count and cancellation decisions precede publication.
        public void Report(FileOperationProgress value) => report(value);
    }
}
