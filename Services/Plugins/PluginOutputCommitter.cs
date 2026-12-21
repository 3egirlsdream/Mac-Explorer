using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services.Impl;
using MacExplorer.PluginSdk;

namespace MacExplorer.Services.Plugins;

internal static class PluginOutputCommitter
{
    public static async Task<string[]> CommitAsync(PluginOutput[] outputs, IReadOnlyList<PluginFile> files,
        string workDirectory, CancellationToken token, Action<string>? outputCommitted = null)
    {
        if (outputs is not { Length: > 0 and <= 500 }) throw new InvalidDataException("插件未返回有效输出文件。");
        token.ThrowIfCancellationRequested();
        var sources = files.Select(file => Path.GetFullPath(file.Path)).ToHashSet(PlatformPath.Comparer);
        var root = PlatformPath.Normalize(workDirectory);
        var validated = new List<(string Path, string ParentDirectory, string? Subdirectory, string SuggestedName)>(outputs.Length);
        // Validate the entire batch before exposing any output in a user directory.
        foreach (var output in outputs)
        {
            token.ThrowIfCancellationRequested();
            if (output == null) throw new InvalidDataException("插件输出条目为空。");
            var relativeOutput = Path.GetRelativePath(root, output.Path).Replace('\\', '/');
            var path = PluginPackage.ContainedPath(root, relativeOutput);
            if (!File.Exists(path) || new FileInfo(path).Length == 0 ||
                string.IsNullOrWhiteSpace(output.SuggestedName) || output.SuggestedName is "." or ".." ||
                output.SuggestedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Path.GetFileName(output.SuggestedName) != output.SuggestedName || output.SuggestedName.Contains('\\'))
                throw new InvalidDataException("插件输出文件或建议名称无效。");
            string? subdirectory = null;
            if (!string.IsNullOrEmpty(output.Subdirectory))
            {
                if (string.IsNullOrWhiteSpace(output.Subdirectory) || output.Subdirectory is "." or ".." ||
                    output.Subdirectory.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    Path.GetFileName(output.Subdirectory) != output.Subdirectory ||
                    output.Subdirectory.Contains('/') || output.Subdirectory.Contains('\\'))
                    throw new InvalidDataException("插件输出子目录名称无效。");
                subdirectory = output.Subdirectory;
            }
            for (var current = path; !string.IsNullOrEmpty(current) && !string.Equals(current, root, PlatformPath.Comparison); current = Path.GetDirectoryName(current))
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("插件输出不允许符号链接。");
            var source = ResolveSource(output, files, sources);
            validated.Add((path, Path.GetDirectoryName(source)!, subdirectory, output.SuggestedName));
        }
        var allocatedSubdirectories = new Dictionary<(string Parent, string Name), string>(PathSubdirKeyComparer.Instance);
        var results = new List<string>(validated.Count);
        foreach (var (path, parentDirectory, subdirectory, suggestedName) in validated)
        {
            var targetDirectory = parentDirectory;
            if (subdirectory != null)
            {
                var key = (parentDirectory, subdirectory);
                if (!allocatedSubdirectories.TryGetValue(key, out targetDirectory))
                {
                    targetDirectory = AllocateUniqueDirectory(parentDirectory, subdirectory);
                    allocatedSubdirectories[key] = targetDirectory;
                }
            }
            var destination = Path.Combine(targetDirectory, suggestedName);
            // Each output is atomic, not the whole batch. Keep complete outputs on
            // cancellation/failure, but never force the user to finish the remaining I/O.
            var committed = await CopyOutputAsync(path, destination, token);
            results.Add(committed);
            outputCommitted?.Invoke(committed);
        }
        return results.ToArray();
    }

    private static string AllocateUniqueDirectory(string parentDirectory, string subdirectory)
    {
        var candidate = Path.Combine(parentDirectory, subdirectory);
        for (var suffix = 2; Directory.Exists(candidate) || File.Exists(candidate); suffix++)
            candidate = Path.Combine(parentDirectory, $"{subdirectory} {suffix}");
        Directory.CreateDirectory(candidate);
        return candidate;
    }

    private static string ResolveSource(PluginOutput output, IReadOnlyList<PluginFile> files, HashSet<string> sources)
    {
        if (output.SourcePath is { Length: > 0 } source)
        {
            var path = Path.GetFullPath(source);
            if (!sources.Contains(path)) throw new InvalidDataException("插件输出引用了本次调用之外的来源文件。");
            return path;
        }
        if (files.Count == 1) return Path.GetFullPath(files[0].Path);
        throw new InvalidDataException("插件一次处理多个文件时，每个输出都必须指定来源文件。");
    }

    internal static Task<string> CommitOutputAsync(string temporaryOutput, string source, string extension, CancellationToken token)
    {
        var destination = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source)
            + (extension.Length == 0 ? "" : "." + extension));
        return CopyOutputAsync(temporaryOutput, destination, token);
    }

    private sealed class PathSubdirKeyComparer : IEqualityComparer<(string Parent, string Name)>
    {
        public static readonly PathSubdirKeyComparer Instance = new();

        public bool Equals((string Parent, string Name) x, (string Parent, string Name) y)
            => PlatformPath.PathsEqual(PlatformPath.Normalize(x.Parent), PlatformPath.Normalize(y.Parent)) &&
               string.Equals(x.Name, y.Name, PlatformPath.Comparison);

        public int GetHashCode((string Parent, string Name) obj)
            => HashCode.Combine(
                PlatformPath.Comparer.GetHashCode(PlatformPath.Normalize(obj.Parent)),
                PlatformPath.Comparer.GetHashCode(obj.Name));
    }

    private static Task<string> CopyOutputAsync(string temporaryOutput, string destination, CancellationToken token)
        => NewFileWriter.WriteAsync(destination, async (output, cancellationToken) =>
        {
            await using var input = File.OpenRead(temporaryOutput);
            await input.CopyToAsync(output, cancellationToken);
        }, token);
}
