using MacExplorer.Models;

namespace MacExplorer.Services;

public enum ArchiveExtractionMode { CurrentFolder, NamedFolder, Smart }

public sealed record ArchiveExtractionOptions(string Directory, ArchiveExtractionMode Mode,
    IReadOnlyList<string>? EntryKeys = null, string RelativeTo = "");

public interface IArchiveService
{
    bool IsArchiveFile(string filePath);

    Task<IReadOnlyList<FileSystemEntry>> GetArchiveContentsAsync(
        string archivePath, string internalPath = "", string? password = null);

    Task ExtractAsync(
        string archivePath, string destinationPath,
        IProgress<ArchiveProgress>? progress = null,
        CancellationToken ct = default,
        string? password = null);

    /// <returns>The actual archive-named output folder, or null when the output has no such root.</returns>
    async Task<string?> ExtractAsync(string archivePath, ArchiveExtractionOptions options,
        IProgress<ArchiveProgress>? progress = null, CancellationToken ct = default,
        string? password = null)
    {
        await ExtractAsync(archivePath, options.Directory, progress, ct, password);
        return null;
    }

    Task<string> ExtractEntryToTempAsync(
        string archivePath, string entryKey, string? password = null);

    /// <summary>
    /// Releases a temporary preview extraction previously returned by
    /// <see cref="ExtractEntryToTempAsync"/>. Implementations must only delete
    /// GUID temporary roots they created themselves.
    /// </summary>
    bool TryReleaseTemporaryPreviewFile(string path) => false;

    /// <summary>检测压缩包是否加密（通过尝试读取第一个文件条目流）。</summary>
    bool IsEncrypted(string archivePath);

    Task<string?> ReadSavedPasswordAsync(string archivePath, CancellationToken ct)
        => Task.FromResult<string?>(null);

    Task VerifyBrowsingPasswordAsync(string archivePath, string password, CancellationToken ct)
        => Task.CompletedTask;

    /// <returns>The actual output file path (may differ from the requested name due to deduplication).</returns>
    Task<string> CompressAsync(
        CompressOptions options,
        IProgress<ArchiveProgress>? progress = null,
        CancellationToken ct = default);
}
