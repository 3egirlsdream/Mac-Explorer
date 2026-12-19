using MacExplorer.Models;

namespace MacExplorer.Services;

public interface IFileService
{
    Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default);
    IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
        string path, int batchSize = 256, CancellationToken cancellationToken = default);
    Task<FileSystemEntry?> GetEntryAsync(string path);
    Task<bool> ExistsAsync(string path);
    Task<string> CreateFolderAsync(string parentPath, string name);
    // New files never overwrite an existing entry. The returned path is authoritative:
    // providers may add a numeric suffix when the requested name is already occupied.
    Task<string> CreateFileAsync(string parentPath, string name);
    Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content);
    Task DeleteAsync(string path, bool moveToTrash = true);
    async Task<string?> TrashWithResultAsync(string path)
    { await DeleteAsync(path, true); return null; }
    Task RenameAsync(string path, string newName);
    Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false);
    Task CopyAsync(string sourcePath, string destinationDirectory);
    async Task<string> CopyWithProgressAsync(string sourcePath, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        await CopyAsync(sourcePath, destinationDirectory);
        return CombinePath(destinationDirectory, Path.GetFileName(sourcePath));
    }
    string GetParentPath(string path);
    string CombinePath(string directory, string name);
    IReadOnlyList<string> GetVolumes();
    string HomeDirectory { get; }
    string RootDirectory { get; }
    string TrashDirectory { get; }
    Task DeletePermanentlyAsync(string path);
    bool CanEmptyTrashDirectly => true;
    Task EmptyTrashAsync();
    Task ResolveAppIconsAsync(
        IEnumerable<FileSystemEntry> entries,
        Action? onBatchResolved = null,
        CancellationToken cancellationToken = default);
    bool IsCrossVolume(string sourcePath, string destinationPath);
    Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory,
        IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default);
}
