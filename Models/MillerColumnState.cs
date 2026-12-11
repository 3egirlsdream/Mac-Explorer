namespace MacExplorer.Models;

/// <summary>
/// Runtime state for a single vertical column in Miller Column View.
/// Column 0 mirrors the root directory; columns 1..N load asynchronously via FileListDataPipeline.
/// </summary>
public sealed class MillerColumnState
{
    public int Index { get; internal set; }
    public string DirectoryPath { get; internal set; } = string.Empty;
    public IReadOnlyList<FileSystemEntry> RawEntries { get; internal set; } = [];
    public IReadOnlyList<FileSystemEntry> Entries { get; internal set; } = [];
    public string? ExpandedChildPath { get; internal set; }
    public bool IsLoading { get; internal set; }
    public bool HasError { get; internal set; }
    public string? ErrorMessage { get; internal set; }
    public bool IsRoot => Index == 0;
}
