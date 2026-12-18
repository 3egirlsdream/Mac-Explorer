namespace MacExplorer.Services;

public interface IQuickLookService
{
    bool IsAvailable => true;
    Task PreviewFileAsync(string filePath);

    async Task<bool> TryPreviewFileAsync(string filePath)
    {
        await PreviewFileAsync(filePath).ConfigureAwait(false);
        return true;
    }
}
