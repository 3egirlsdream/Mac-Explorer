using MacExplorer.Models;

namespace MacExplorer.Services;

/// <summary>
/// Records and undoes reversible local file operations.
/// </summary>
public interface IFileOperationHistoryService
{
    IReadOnlyList<FileOperationRecord> Records => [];
    event Action? HistoryChanged { add { } remove { } }
    Task<UndoOperationResult> UndoAsync(Guid id) => Task.FromResult(new UndoOperationResult(false, "", []));
    void ClearHistory() { }
    Task ClearHistoryAsync() { ClearHistory(); return Task.CompletedTask; }
    Task RecordCreatedAsync(string path, bool isCopy = false) => Task.CompletedTask;
    Task RecordIrreversibleAsync(string path, string reason) => Task.CompletedTask;
    Task RecordReplacementAsync(string source, string target, string backup, string ownerDirectory) => Task.CompletedTask;
    Task RecordRemovedDirectoryAsync(string path) => Task.CompletedTask;
    /// <summary>Record a rename operation for potential undo.</summary>
    Task RecordRenameAsync(string oldPath, string newPath);

    async Task<Guid?> RecordBatchRenameAsync(IReadOnlyList<BatchRenamePreviewItem> items, Guid? batchId = null)
    {
        foreach (var item in items) await RecordRenameAsync(item.OriginalPath, item.NewPath);
        return null;
    }
    Task<bool> UndoBatchAsync(Guid batchId) => Task.FromResult(false);

    /// <summary>Record a move-to-trash operation for potential undo.</summary>
    Task RecordTrashAsync(string originalPath, string trashedPath);

    async Task RecordTrashBatchAsync(IReadOnlyList<(string OriginalPath, string TrashPath)> items)
    {
        foreach (var (orig, trashed) in items) await RecordTrashAsync(orig, trashed).ConfigureAwait(false);
    }

    /// <summary>Record a move operation for potential undo.</summary>
    Task RecordMoveAsync(string oldPath, string newPath);

    /// <summary>Undo the most recent reversible operation. Returns true if an operation was undone.</summary>
    Task<bool> UndoLastAsync();

    /// <summary>Check if there are any undoable operations.</summary>
    bool CanUndo { get; }
}

/// <summary>Represents a single undoable file operation.</summary>
public enum FileOperationKind
{
    Rename,
    MoveToTrash,
    Move,
    BatchRename,
    Copy,
    Create,
    Irreversible,
    Replace,
    RemoveEmptyDirectory
}

/// <summary>Represents a recorded file operation that can be undone.</summary>
public class FileOperationRecord
{
    public string? BackupPath { get; set; }
    public string? BackupDirectory { get; set; }
    internal FileIdentitySnapshot? BackupSnapshot { get; set; }
    public string? TaskId { get; set; }
    public string? UnavailableReason { get; set; }
    public bool IsUndone { get; set; }
    public bool CanUndo => !IsUndone && UnavailableReason == null
        && (Kind != FileOperationKind.MoveToTrash || Snapshot != null);
    public bool HasUndoableItems => CanUndo || Children.Any(r => r.HasUndoableItems);
    public List<FileOperationRecord> Children { get; set; } = [];
    internal Dictionary<string, FileIdentitySnapshot?> RenameSnapshots { get; } = [];
    internal FileIdentitySnapshot? Snapshot { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public List<BatchRenamePreviewItem> RenameItems { get; set; } = [];
    public FileOperationKind Kind { get; set; }
    public string OriginalPath { get; set; } = "";
    public string CurrentPath { get; set; } = "";
    public DateTime Timestamp { get; set; } = DateTime.Now;
}

public sealed record UndoOperationResult(bool Success, string Message, IReadOnlyList<string> Warnings);
