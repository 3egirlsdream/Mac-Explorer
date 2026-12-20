using MacExplorer.Services.Impl;
using MacExplorer.Models;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private DocumentIndexService? _documentIndex;
    private Func<DocumentIndexService?>? _documentIndexFactory;
    private CancellationTokenSource? _documentIndexCts;
    private DocumentIndexService? DocumentIndex => _documentIndex ??= _documentIndexFactory?.Invoke();
    internal bool HasResolvedDocumentIndex => _documentIndex != null;

    internal void UseDocumentIndex(DocumentIndexService service)
    { _documentIndex = service; _ai.UsesDocumentIndex = true; }

    internal void UseDocumentIndex(Func<DocumentIndexService?> factory)
    { _documentIndexFactory = factory; _ai.UsesDocumentIndex = true; }

    private void CancelDocumentIndex()
    {
        _documentIndexCts?.Cancel();
        _documentIndexCts?.Dispose();
        _documentIndexCts = null;
    }

    private async Task IndexVisibleDocumentsAsync(IReadOnlyList<FileSystemEntry> entries, CancellationToken directoryToken)
    {
        CancelDocumentIndex();
        if (!AiViewModel.IsSupportedOnCurrentPlatform || !_workspaceVisible || !IsAiAnalysisEnabled || IsSearchMode
            || (_settingsService?.Get("ai_analysis_enabled", true) == false)) return;
        if (DocumentIndex is not { } index) return;
        _documentIndexCts = CancellationTokenSource.CreateLinkedTokenSource(directoryToken);
        var token = _documentIndexCts.Token;
        try { await index.IndexDirectoryAsync(entries, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { _logger?.LogWarning(ex, "Document indexing failed"); }
    }

    private void ResumeDocumentIndex()
    {
        if (_disposed || IsHomePage || IsAiView || IsRemoteView || IsArchiveView || IsTagView || IsSearchMode
            || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsSettingsPage) return;
        CancellationToken token;
        lock (_directoryWorkLock) token = _directoryWorkCts.Token;
        _ = IndexVisibleDocumentsAsync(_sortFilter.RawEntries.ToArray(), token);
    }
}
