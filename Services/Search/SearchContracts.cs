using MacExplorer.Models;

namespace MacExplorer.Services.Search;

public enum SearchIndexPhase { Building, Ready, Partial, Unavailable }

public sealed record SearchIndexStatus(string Root, SearchIndexPhase Phase, long IndexedEntries = 0,
    int FailedDirectories = 0, string? Error = null, bool IsLiveScan = false,
    string? CurrentPath = null, bool IsIncremental = false, long ChangedEntries = 0,
    SearchBackendKind Backend = SearchBackendKind.BuiltInSqlite, bool IsFallback = false,
    string? BackendDetail = null)
{
    public bool IsBusy => Phase == SearchIndexPhase.Building;
    public string Description => Backend switch
    {
        SearchBackendKind.Everything => string.IsNullOrEmpty(BackendDetail)
            ? Impl.LocalizationText.Get("search.status.everything_ready")
            : BackendDetail,
        SearchBackendKind.NtfsMftUsn => Phase == SearchIndexPhase.Building
            ? (string.IsNullOrEmpty(BackendDetail)
                ? Impl.LocalizationText.Get("search.status.ntfs_building")
                : BackendDetail)
            : (string.IsNullOrEmpty(BackendDetail)
                ? Impl.LocalizationText.Get("search.status.ntfs_ready")
                : BackendDetail),
        _ when IsLiveScan => IsBusy
            ? "正在扫描当前位置，结果仍在补全"
            : "当前位置扫描完成（按搜索排除规则）",
        _ => Phase switch
        {
            SearchIndexPhase.Building when IsIncremental && !string.IsNullOrEmpty(CurrentPath)
                => $"正在增量更新（已核对 {IndexedEntries:N0} 项，变更 {ChangedEntries:N0} 项）：{(Path.GetFileName(CurrentPath) is { Length: > 0 } incName ? incName : CurrentPath)}",
            SearchIndexPhase.Building when IsIncremental
                => $"正在增量更新（已核对 {IndexedEntries:N0} 项，变更 {ChangedEntries:N0} 项）",
            SearchIndexPhase.Building when !string.IsNullOrEmpty(CurrentPath)
                => $"索引建立中（已处理 {IndexedEntries:N0} 项）：{(Path.GetFileName(CurrentPath) is { Length: > 0 } name ? name : CurrentPath)}",
            SearchIndexPhase.Building => $"索引建立中（已处理 {IndexedEntries:N0} 项），结果仍在补全",
            SearchIndexPhase.Partial when FailedDirectories == 0 && Error is { } error => error,
            SearchIndexPhase.Partial => $"部分范围未更新（{FailedDirectories} 个目录），结果可能不完整",
            SearchIndexPhase.Unavailable => "此位置暂不可访问，显示已有索引",
            _ => "索引已更新（按索引排除规则）"
        }
    };
}

public sealed record SearchSnapshot(IReadOnlyList<FileSystemEntry> Entries, SearchIndexStatus Status, bool HasMore);

public interface ISearchSessionService
{
    IAsyncEnumerable<SearchSnapshot> SearchSnapshotsAsync(string directory, string input, int limit = 500,
        CancellationToken cancellationToken = default);
}

public interface IPinyinInitials
{
    string GetInitials(string name);
}

[Flags]
public enum SearchChangeKind { Unknown = 0, Created = 1, Removed = 2, Renamed = 4, Modified = 8 }

public sealed record SearchChange(string Path, bool IsDirectory, bool MustRescan, ulong EventId,
    bool RestartWatcher = false, SearchChangeKind Kind = SearchChangeKind.Unknown);

public interface ISearchChangeSource
{
    IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows);
}

/// <summary>No UI state, icons, thumbnail work or content reads in the indexing path.</summary>
public sealed record SearchEntry(string Path, string Name, string ParentPath, string Extension,
    string NameKey, string InitialsKey, string ParentKey, long Size, bool IsDirectory, bool IsHidden,
    long CreatedTicks, long ModifiedTicks, bool IsSymbolicLink = false)
{
    internal bool ContentHit { get; init; }
    public IReadOnlyList<DocumentMatch> ContentMatches { get; init; } = [];
    public FileSystemEntry ToFileSystemEntry() => new()
    {
        FullPath = Path, Name = Name, Extension = Extension, Size = Size, SearchMatches = ContentMatches, ContentHit = ContentHit,
        IsDirectory = IsDirectory, IsHidden = IsHidden, IsSymbolicLink = IsSymbolicLink,
        Created = new DateTime(CreatedTicks, DateTimeKind.Utc).ToLocalTime(),
        LastModified = new DateTime(ModifiedTicks, DateTimeKind.Utc).ToLocalTime(),
        IconKey = IsDirectory ? MacExplorer.Services.Impl.FileIconResolver.ResolveBundleIconKey(Extension)
            : MacExplorer.Services.Impl.FileIconResolver.ResolveIconKey(Extension)
    };
}
