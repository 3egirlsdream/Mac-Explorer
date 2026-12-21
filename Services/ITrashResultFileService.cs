using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MacExplorer.Services;

public readonly record struct BatchTrashResult(string SourcePath, string? TrashPath, string? Error, int ErrorCode = 0, bool Skipped = false);

/// <summary>Optional provider capability; providers without it cannot offer accurate Trash undo.</summary>
public interface ITrashResultFileService
{
    Task<string?> TrashWithResultAsync(string path);
}

/// <summary>Optional batch trash capability that dispatches many paths in a single native OS operation.</summary>
public interface IBatchTrashFileService : ITrashResultFileService
{
    Task<IReadOnlyList<BatchTrashResult>> TrashManyAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);
}

internal static class FileTrash
{
    internal static async Task<string?> MoveAsync(IFileService files, string path)
    {
        if (files is ITrashResultFileService provider) return await provider.TrashWithResultAsync(path);
        await files.DeleteAsync(path, true);
        return null;
    }

    internal static async Task<IReadOnlyList<BatchTrashResult>> MoveManyAsync(
        IFileService files,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) return [];
        if (files is IBatchTrashFileService batchProvider)
            return await batchProvider.TrashManyAsync(paths, cancellationToken).ConfigureAwait(false);

        var results = new List<BatchTrashResult>(paths.Count);
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var trashed = await MoveAsync(files, path).ConfigureAwait(false);
                results.Add(new BatchTrashResult(path, trashed, null));
            }
            catch (Exception ex)
            {
                results.Add(new BatchTrashResult(path, null, ex.Message));
            }
        }
        return results;
    }
}
