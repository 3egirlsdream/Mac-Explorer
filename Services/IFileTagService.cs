using MacExplorer.Models;

namespace MacExplorer.Services;

public interface IFileTagService
{
    event EventHandler? TagsChanged;
    event EventHandler<TagRenamedEventArgs>? TagRenamed;

    Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default);
    Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default);
    Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default);
    Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default);
    Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default);
    Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default);
    Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default);
    async Task<FileTagSelection> GetFileTagSelectionAsync(IReadOnlyList<string> filePaths, CancellationToken cancellationToken = default)
    {
        var membership = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in filePaths.Distinct(StringComparer.Ordinal))
            foreach (var tag in await GetFileTagsAsync(path, cancellationToken))
                membership[tag.Name] = membership.GetValueOrDefault(tag.Name) + 1;
        return new(await GetSidebarTagsAsync(cancellationToken), membership);
    }
    Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default);
    Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default);
    Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default);
    async Task<CachedTagCollectionsSnapshot> GetCachedCollectionsSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var tags = await GetSidebarTagsAsync(cancellationToken).ConfigureAwait(false);
        var memberships = new List<(string TagName, string FilePath)>();
        foreach (var tag in tags)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var path in await FindFilePathsAsync(tag, cancellationToken).ConfigureAwait(false))
                memberships.Add((tag.Name, path));
        }
        return new CachedTagCollectionsSnapshot(tags, memberships);
    }
    Task<bool> VerifyCachedPathsAsync(IReadOnlyList<string> filePaths, CancellationToken cancellationToken = default)
        => Task.FromResult(false);
    Task<bool> ReconcileFinderTagsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(false);
    Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default);
    Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default);
    Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default);
    Task DeletePathAsync(string path, CancellationToken cancellationToken = default);
    async Task UpdateOrDeletePathsBatchAsync(IReadOnlyList<(string Source, string? Destination)> items, CancellationToken cancellationToken = default)
    {
        foreach (var (source, destination) in items)
        {
            if (!string.IsNullOrEmpty(destination)) await UpdatePathAsync(source, destination, cancellationToken).ConfigureAwait(false);
            else await DeletePathAsync(source, cancellationToken).ConfigureAwait(false);
        }
    }
}

public interface IFinderTagQueryService
{
    Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default);
}

public sealed record TagSyncResult(int SyncedFiles, int PendingFiles);
public sealed record FileTagSelection(IReadOnlyList<FileTag> Tags, IReadOnlyDictionary<string, int> Membership);
public sealed record CachedTagCollectionsSnapshot(
    IReadOnlyList<FileTag> Tags,
    IReadOnlyList<(string TagName, string FilePath)> Memberships);
public sealed class TagRenamedEventArgs(string oldName, string? newName) : EventArgs
{
    public string OldName { get; } = oldName;
    public string? NewName { get; } = newName;
}

public sealed record NativeFileTag(string Name, int ColorId = 0);

public interface IFileTagStore
{
    bool IsSupported => true;
    Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default);
    Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default);
}
