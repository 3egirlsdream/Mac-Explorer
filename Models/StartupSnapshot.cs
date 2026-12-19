using MacExplorer.Services;

namespace MacExplorer.Models;

/// <summary>
/// Compact, AOT-safe visual startup cache used only to render sidebar and Home immediately on cold launch.
/// Live services always reconcile in the background and update changed sections in place.
/// </summary>
internal sealed record StartupSnapshot
{
    public const int CurrentVersion = 1;

    public int Version { get; init; } = CurrentVersion;
    public DateTime SavedUtc { get; init; }

    public VolumeInfo[] LocalVolumes { get; init; } = [];
    public VolumeInfo[] ExternalVolumes { get; init; } = [];
    public DiskInfo[] Disks { get; init; } = [];

    public SnapshotPinnedFolder[] PinnedFolders { get; init; } = [];
    public SnapshotPinnedGroup[] PinnedGroups { get; init; } = [];
    public FileTag[] SidebarTags { get; init; } = [];

    public HomeSectionPreferences HomePreferences { get; init; } = new();
    [System.Text.Json.Serialization.JsonInclude]
    internal TabGroupPreset[] Presets { get; init; } = [];
    public SnapshotFolderRow[] FrequentFolders { get; init; } = [];
    public SnapshotInboxRow[] InboxItems { get; init; } = [];
    public FileTag[] CollectionTags { get; init; } = [];
    public SnapshotTagMembership[] CollectionMemberships { get; init; } = [];
    public SnapshotEntry[] CollectionEntries { get; init; } = [];
}

public sealed record SnapshotPinnedFolder(
    int Id,
    int GroupId,
    string FolderPath,
    string DisplayName,
    int SortOrder,
    bool CanExpand);

public sealed record SnapshotPinnedGroup(
    int Id,
    string Name,
    int SortOrder);

public sealed record SnapshotFolderRow(
    SnapshotEntry Entry,
    DateTime LastUsedUtc,
    string? GitBranch);

public sealed record SnapshotInboxRow(
    SnapshotEntry Entry,
    DateTime TimestampUtc,
    bool IsFromDownloads,
    bool IsRecorded);

public sealed record SnapshotTagMembership(
    string TagName,
    string FilePath);

public sealed record SnapshotEntry(
    string FullPath,
    string Name,
    string Extension,
    bool IsDirectory,
    long Size,
    DateTime LastModifiedUtc,
    DateTime CreatedUtc,
    bool IsReadable = true)
{
    public static SnapshotEntry FromEntry(FileSystemEntry entry)
        => new(
            entry.FullPath,
            entry.Name,
            entry.Extension,
            entry.IsDirectory,
            entry.Size,
            entry.LastModified == default ? default : entry.LastModified.ToUniversalTime(),
            entry.Created == default ? default : entry.Created.ToUniversalTime(),
            entry.IsReadable);

    public FileSystemEntry ToEntry()
        => new()
        {
            FullPath = FullPath,
            Name = string.IsNullOrEmpty(Name) ? Path.GetFileName(FullPath) : Name,
            Extension = Extension,
            IsDirectory = IsDirectory,
            Size = Size,
            LastModified = LastModifiedUtc == default ? default : LastModifiedUtc.ToLocalTime(),
            Created = CreatedUtc == default ? default : CreatedUtc.ToLocalTime(),
            IsReadable = IsReadable
        };
}
