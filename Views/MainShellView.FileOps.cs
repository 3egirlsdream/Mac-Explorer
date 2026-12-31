using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Real, testable file operations coordinator, column filter engine, and archive helper
/// for the AwAUI shell. Reuses <see cref="FileListViewModel.PasteAsync"/> and shared
/// <see cref="CompositeFileService"/> / <see cref="IBackgroundTaskManager"/> /
/// <see cref="IFileOperationHistoryService"/> pipelines whenever available, and provides
/// a failure-safe recursive preflight, directory-merge, staged atomic replacement,
/// batch cancellation, and non-repeating undo fallback when running headless or with a
/// custom conflict resolver.
/// </summary>
public sealed class FileOperationsCoordinator
{
    private readonly IServiceProvider? _services;
    private readonly Func<FileListViewModel> _getActiveList;
    private readonly Action<string>? _onSelectPath;
    private readonly Action<string>? _onPendingRename;
    private readonly Action? _onInvalidate;
    private readonly Action<string?>? _onDirectoryMutated;

    private readonly List<string> _internalClipboardPaths = [];
    private bool _internalClipboardIsCut;
    private bool _usingInternalClipboardFallback;

    private readonly Stack<UndoStackEntry> _undoStack = new();
    private readonly SemaphoreSlim _undoGate = new(1, 1);
    private readonly object _deleteGate = new();
    private readonly HashSet<FileListViewModel> _activeFileListDeletes = [];

    private static readonly string UndoTrashRoot =
        Path.Combine(Path.GetTempPath(), "MacExplorer.AwAUI.UndoTrash");

    // Deterministic internal test hooks (null in production, zero overhead).
    internal Func<string, string, Exception?>? BeforeLocalPublishHookForTests { get; set; }
    internal Action<string, string>? AfterReplacementPublishedBeforeSourceDeleteHookForTests { get; set; }
    internal Action<string>? BeforeDeleteSourceEntryHookForTests { get; set; }
    internal Func<string, string, string, string?, bool, Task<bool>>? ConfirmDeleteHookForTests { get; set; }

    private sealed class UndoStackEntry(DateTime timestampUtc, Guid? historyRecordIdAtPush, UndoStep step)
    {
        public DateTime TimestampUtc { get; } = timestampUtc;
        public Guid? HistoryRecordIdAtPush { get; } = historyRecordIdAtPush;
        public UndoStep Step { get; } = step;
        public bool IsUnavailable { get; set; }
    }

    private abstract record UndoStep;
    private sealed record UndoCreateStep(string CreatedPath, bool IsDirectory, FileIdentitySnapshot? Snapshot = null) : UndoStep;
    private sealed record UndoRenameStep(string OldPath, string NewPath, FileIdentitySnapshot? Snapshot = null) : UndoStep;
    private sealed record UndoMoveStep(string OldPath, string NewPath, bool IsDirectory, FileIdentitySnapshot? Snapshot = null) : UndoStep;
    private sealed record UndoDeleteBackupStep(string OriginalPath, string BackupPath, bool IsDirectory) : UndoStep;
    private sealed record UndoReplaceStep(
        string SourcePath,
        string TargetPath,
        string BackupPath,
        string BackupRoot,
        bool IsMove,
        FileIdentitySnapshot? TargetSnapshot,
        FileIdentitySnapshot? BackupSnapshot) : UndoStep;
    private sealed record UndoRemoveEmptyDirectoryStep(string DirectoryPath) : UndoStep;
    private sealed record UndoBatchStep(IReadOnlyList<UndoStep> Steps) : UndoStep;

    private enum UndoOutcome
    {
        Applied,
        Missing,
        Blocked
    }

    private enum PlannedActionKind
    {
        NoOp,
        Skip,
        CreateNew,
        Replace,
        MergeDirectory
    }

    private sealed class InventoryNode(
        string fullPath,
        string name,
        bool isDirectory,
        bool isSymbolicLink,
        string? linkTarget,
        long size,
        DateTime lastModifiedUtc,
        DateTime createdUtc,
        FileIdentitySnapshot? identity)
    {
        public string FullPath { get; } = fullPath;
        public string Name { get; } = name;
        public bool IsDirectory { get; } = isDirectory;
        public bool IsSymbolicLink { get; } = isSymbolicLink;
        public string? LinkTarget { get; } = linkTarget;
        public long Size { get; } = size;
        public DateTime LastModifiedUtc { get; } = lastModifiedUtc;
        public DateTime CreatedUtc { get; } = createdUtc;
        public FileIdentitySnapshot? Identity { get; } = identity;
        public List<InventoryNode> Children { get; } = [];
    }

    private sealed record TargetSnapshot(
        string FullPath,
        bool IsDirectory,
        bool IsSymbolicLink,
        long Size,
        DateTime LastModifiedUtc,
        DateTime CreatedUtc,
        FileIdentitySnapshot? Identity);

    private sealed class PlannedNode(
        InventoryNode source,
        string targetPath,
        PlannedActionKind action,
        TargetSnapshot? expectedTarget,
        bool fromBatch)
    {
        public InventoryNode Source { get; } = source;
        public string TargetPath { get; } = targetPath;
        public PlannedActionKind Action { get; } = action;
        public TargetSnapshot? ExpectedTarget { get; } = expectedTarget;
        public bool FromBatch { get; } = fromBatch;
        public List<PlannedNode> Children { get; } = [];
    }

    private sealed class DelegateConflictResolver(
        Func<FileConflict, CancellationToken, Task<FileConflictDecision>> resolver) : IFileConflictResolver
    {
        public async Task<FileConflictDecision> ResolveAsync(FileConflict conflict, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var decision = await resolver(conflict, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return decision;
        }
    }

    public FileOperationsCoordinator(
        IServiceProvider? services,
        Func<FileListViewModel> getActiveList,
        Action<string>? onSelectPath = null,
        Action<string>? onPendingRename = null,
        Action? onInvalidate = null,
        Action<string?>? onDirectoryMutated = null)
    {
        _services = services;
        _getActiveList = getActiveList ?? throw new ArgumentNullException(nameof(getActiveList));
        _onSelectPath = onSelectPath;
        _onPendingRename = onPendingRename;
        _onInvalidate = onInvalidate;
        _onDirectoryMutated = onDirectoryMutated;
    }

    public IReadOnlyList<string> ClipboardPaths
    {
        get
        {
            if (_usingInternalClipboardFallback)
                return _internalClipboardPaths;

            var clip = _services?.GetService<IClipboardService>();
            if (clip != null)
            {
                try
                {
                    var entry = clip.GetClipboardEntry();
                    return entry is { IsEmpty: false } ? entry.SourcePaths : [];
                }
                catch
                {
                }
            }

            return _internalClipboardPaths;
        }
    }

    public bool IsCutOperation
    {
        get
        {
            if (_usingInternalClipboardFallback)
                return _internalClipboardIsCut;

            var clip = _services?.GetService<IClipboardService>();
            if (clip != null)
            {
                try
                {
                    var entry = clip.GetClipboardEntry();
                    return entry is { IsEmpty: false, Operation: ClipboardOperation.Cut };
                }
                catch
                {
                }
            }

            return _internalClipboardIsCut;
        }
    }

    public bool CanUndo
    {
        get
        {
            if (HasAvailableLocalUndo())
                return true;
            try
            {
                return _services?.GetService<IFileOperationHistoryService>()?.CanUndo == true;
            }
            catch
            {
                return false;
            }
        }
    }

    // ── Column Filter Engine (matches FileListHeaderView bucket labels 1:1) ──

    public static List<FileSystemEntry> ApplyColumnFilters(
        IReadOnlyList<FileSystemEntry> entries,
        IReadOnlyDictionary<string, HashSet<string>>? filters)
    {
        if (entries.Count == 0)
            return [];

        if (filters == null || filters.Count == 0)
            return [.. entries];

        var active = new List<(string Key, HashSet<string> Values)>();
        foreach (var kv in filters)
        {
            if (kv.Value != null && kv.Value.Count > 0)
                active.Add((kv.Key.ToLowerInvariant(), kv.Value));
        }

        if (active.Count == 0)
            return [.. entries];

        var result = new List<FileSystemEntry>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var matchedAll = true;
            for (var c = 0; c < active.Count; c++)
            {
                var (colKey, allowed) = active[c];
                var bucket = GetFilterBucket(colKey, entry);
                if (!allowed.Contains(bucket))
                {
                    matchedAll = false;
                    break;
                }
            }
            if (matchedAll)
                result.Add(entry);
        }
        return result;
    }

    private static string GetFilterBucket(string normalizedColumnKey, FileSystemEntry e)
        => normalizedColumnKey switch
        {
            "name" => e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "#",
            "type" => string.IsNullOrWhiteSpace(e.KindText) ? "文件" : e.KindText,
            "size" => e.IsDirectory ? "文件夹" : e.Size switch
            {
                < 1024 => "< 1 KB",
                < 1024 * 1024 => "1 KB – 1 MB",
                < 100 * 1024 * 1024 => "1 MB – 100 MB",
                _ => "> 100 MB"
            },
            "modified" => e.LastModified == default ? "未知" : e.LastModified.ToString("yyyy-MM"),
            "created" => e.Created == default ? "未知" : e.Created.ToString("yyyy-MM"),
            "extension" => e.IsDirectory
                ? "文件夹"
                : (string.IsNullOrWhiteSpace(e.ExtensionText) ? "无后缀" : e.ExtensionText),
            _ => e.KindText
        };

    // ── Archive Helpers ──

    public static bool IsArchiveFile(FileSystemEntry entry)
    {
        if (entry.IsDirectory) return false;
        return ArchiveFormats.IsArchive(entry.FullPath) || ArchiveFormats.IsArchive(entry.Name);
    }

    public static string ToArchiveVirtualPath(string archivePath)
        => ArchivePathHelper.Build(archivePath, string.Empty);

    // ── Clipboard Operations ──

    private enum ArchiveClipboardAction
    {
        Copy,
        Cut
    }

    private enum ArchiveClipboardDisposition
    {
        NotArchive,
        AllowWritableZipCopy,
        Block
    }

    private static ArchiveClipboardDisposition EvaluateArchiveClipboardGuard(
        FileListViewModel? fl,
        IReadOnlyList<FileSystemEntry>? items,
        IClipboardService? clipboard,
        ArchiveClipboardAction action,
        out FileSystemEntry[] archiveItems)
    {
        archiveItems = [];
        if (items == null || items.Count == 0)
            return ArchiveClipboardDisposition.Block;

        var inArchiveView = fl?.IsArchiveView == true;
        var hasArchiveItem = false;
        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (entry != null && !string.IsNullOrWhiteSpace(entry.FullPath)
                && ArchivePathHelper.IsArchivePath(entry.FullPath))
            {
                hasArchiveItem = true;
                break;
            }
        }

        if (!inArchiveView && !hasArchiveItem)
            return ArchiveClipboardDisposition.NotArchive;

        // Archive cut is unsupported across all archive views (read-only and writable ZIP).
        if (action != ArchiveClipboardAction.Copy)
            return ArchiveClipboardDisposition.Block;

        if (fl == null
            || !fl.IsArchiveView
            || fl.IsBrowseOnly
            || fl.IsDirectoryLoading
            || !fl.CanModifyArchive
            || clipboard == null
            || string.IsNullOrWhiteSpace(fl.CurrentArchivePath)
            || !fl.TryGetZipDestination(null, out var activeArchivePath, out _)
            || !string.Equals(activeArchivePath, fl.CurrentArchivePath, StringComparison.Ordinal))
        {
            return ArchiveClipboardDisposition.Block;
        }

        var currentDir = (fl.CurrentArchiveInternalPath ?? string.Empty).Trim('/');
        var expectedPrefix = currentDir.Length == 0 ? string.Empty : currentDir + "/";
        var valid = new List<FileSystemEntry>(items.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (entry == null || entry.IsVirtual || string.IsNullOrWhiteSpace(entry.FullPath))
                return ArchiveClipboardDisposition.Block;
            if (!ArchivePathHelper.IsArchivePath(entry.FullPath))
                return ArchiveClipboardDisposition.Block;

            var (archivePath, internalPath) = ArchivePathHelper.Parse(entry.FullPath);
            if (!string.Equals(archivePath, activeArchivePath, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(internalPath))
            {
                return ArchiveClipboardDisposition.Block;
            }

            if (expectedPrefix.Length > 0
                && (!internalPath.StartsWith(expectedPrefix, StringComparison.Ordinal)
                    || internalPath.Length <= expectedPrefix.Length))
            {
                return ArchiveClipboardDisposition.Block;
            }

            if (seen.Add(entry.FullPath))
                valid.Add(entry);
        }

        if (valid.Count == 0)
            return ArchiveClipboardDisposition.Block;

        archiveItems = valid.ToArray();
        return ArchiveClipboardDisposition.AllowWritableZipCopy;
    }

    private static bool CanMutateArchiveTarget(FileListViewModel? fl, string targetDir)
    {
        if (fl == null
            || string.IsNullOrWhiteSpace(targetDir)
            || !ArchivePathHelper.IsArchivePath(targetDir)
            || !fl.IsArchiveView
            || fl.IsBrowseOnly
            || fl.IsDirectoryLoading
            || !fl.CanModifyArchive
            || string.IsNullOrWhiteSpace(fl.CurrentArchivePath)
            || !PathsEqual(targetDir, fl.CurrentPath)
            || !PathsEqual(targetDir, fl.ActiveOperationDirectory))
        {
            return false;
        }

        var (archivePath, internalPath) = ArchivePathHelper.Parse(targetDir);
        return string.Equals(archivePath, fl.CurrentArchivePath, StringComparison.Ordinal)
            && string.Equals(
                internalPath.Trim('/'),
                (fl.CurrentArchiveInternalPath ?? string.Empty).Trim('/'),
                StringComparison.Ordinal)
            && fl.TryGetZipDestination(null, out var activeZipPath, out _)
            && string.Equals(activeZipPath, fl.CurrentArchivePath, StringComparison.Ordinal);
    }

    private static bool CanCreateInArchive(FileListViewModel? fl, string targetDir)
    {
        if (fl == null
            || fl.IsBrowseOnly
            || fl.IsNetworkPage
            || fl.IsDiskManagementPage
            || fl.IsGitWorkspacePage
            || fl.IsSettingsPage
            || fl.IsPluginPage
            || !fl.CanCreateItems)
        {
            return false;
        }

        return CanMutateArchiveTarget(fl, targetDir);
    }

    public async Task<int> CopySelectedAsync(IReadOnlyList<FileSystemEntry> items)
    {
        if (items == null || items.Count == 0) return 0;

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true }) return 0;

        var clipboard = _services?.GetService<IClipboardService>();
        var archiveDisposition = EvaluateArchiveClipboardGuard(
            fl, items, clipboard, ArchiveClipboardAction.Copy, out var archiveItems);

        if (archiveDisposition == ArchiveClipboardDisposition.Block)
            return 0;

        if (archiveDisposition == ArchiveClipboardDisposition.AllowWritableZipCopy)
        {
            var previousEntry = SafeGetClipboardEntry(clipboard!);
            var previousPending = clipboard!.PendingFileCopy;
            var previousStatus = fl!.StatusText;
            var expectedStatus = LocalizationText.Get("已拷贝 {0} 项", archiveItems.Length);
            if (string.Equals(previousStatus, expectedStatus, StringComparison.Ordinal))
                fl.StatusText = string.Empty;

            fl.SetSelection(archiveItems, archiveItems[0]);
            await fl.CopySelectedAsync();
            if (fl.CutPaths.Count > 0) fl.CutPaths.Clear();

            var copied = string.Equals(fl.StatusText, expectedStatus, StringComparison.Ordinal)
                || !ReferenceEquals(SafeGetClipboardEntry(clipboard), previousEntry)
                || !ReferenceEquals(clipboard.PendingFileCopy, previousPending);
            if (!copied)
            {
                if (string.IsNullOrEmpty(fl.StatusText) && !string.IsNullOrEmpty(previousStatus))
                    fl.StatusText = previousStatus;
                _onInvalidate?.Invoke();
                return 0;
            }

            ClearInternalClipboard();
            var singleName = archiveItems.Length == 1
                ? (!string.IsNullOrWhiteSpace(archiveItems[0].Name)
                    ? archiveItems[0].Name
                    : Path.GetFileName(ArchivePathHelper.Parse(archiveItems[0].FullPath).internalPath.TrimEnd('/')))
                : string.Empty;
            ToastManager.Show(
                archiveItems.Length == 1 ? $"已复制“{singleName}”" : $"已复制 {archiveItems.Length} 项",
                "info");
            _onInvalidate?.Invoke();
            return archiveItems.Length;
        }

        var paths = ExtractValidPaths(items);
        if (paths.Length == 0) return 0;

        if (clipboard != null)
        {
            ClearInternalClipboard();
            if (fl != null && fl.CutPaths.Count > 0)
                fl.CutPaths.Clear();

            var acceptedBySystem = false;
            try
            {
                clipboard.CopyFiles(paths);
                acceptedBySystem = clipboard.GetClipboardEntry() is { IsEmpty: false };
            }
            catch
            {
                // Headless / sandboxed environments may not have a native pasteboard.
            }

            if (!acceptedBySystem)
            {
                SetInternalClipboard(paths, isCut: false);
            }
        }
        else
        {
            SetInternalClipboard(paths, isCut: false);
        }

        ToastManager.Show(paths.Length == 1 ? $"已复制“{Path.GetFileName(paths[0])}”" : $"已复制 {paths.Length} 项", "info");
        _onInvalidate?.Invoke();
        return paths.Length;
    }

    public Task<int> CutSelectedAsync(IReadOnlyList<FileSystemEntry> items)
    {
        if (items == null || items.Count == 0) return Task.FromResult(0);

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true }) return Task.FromResult(0);

        var clipboard = _services?.GetService<IClipboardService>();
        if (EvaluateArchiveClipboardGuard(fl, items, clipboard, ArchiveClipboardAction.Cut, out _) != ArchiveClipboardDisposition.NotArchive)
            return Task.FromResult(0);

        var paths = ExtractValidPaths(items);
        if (paths.Length == 0) return Task.FromResult(0);

        var sourceTag = fl?.CurrentTag;

        if (clipboard != null)
        {
            ClearInternalClipboard();
            var acceptedBySystem = false;
            try
            {
                clipboard.CutFiles(paths, sourceTag);
                acceptedBySystem = clipboard.GetClipboardEntry() is { IsEmpty: false };
            }
            catch
            {
                // Headless / sandboxed environments may not have a native pasteboard.
            }

            if (fl != null)
            {
                fl.CutPaths.Clear();
                foreach (var p in paths)
                    fl.CutPaths.Add(p);
            }

            if (!acceptedBySystem)
            {
                SetInternalClipboard(paths, isCut: true);
            }
        }
        else
        {
            SetInternalClipboard(paths, isCut: true);
        }

        ToastManager.Show(paths.Length == 1 ? $"已剪切“{Path.GetFileName(paths[0])}”" : $"已剪切 {paths.Length} 项", "info");
        _onInvalidate?.Invoke();
        return Task.FromResult(paths.Length);
    }

    public bool HasClipboardItems(IClipboardService? clipboard = null)
    {
        if (_usingInternalClipboardFallback && _internalClipboardPaths.Count > 0)
            return true;

        var clip = clipboard ?? _services?.GetService<IClipboardService>();
        if (clip != null)
        {
            try
            {
                if (clip.PendingFileCopy != null)
                    return true;
                // Probe GetPasteKind first so MacClipboardService invalidates stale in-app entries
                // when an external app updated the system pasteboard.
                if (clip.GetPasteKind() != ClipboardPasteKind.None)
                    return true;
                if (clip.HasPasteableContent)
                    return true;
                if (clip.HasClipboardFiles || clip.GetClipboardEntry() is { IsEmpty: false })
                    return true;
            }
            catch
            {
            }
        }

        return _internalClipboardPaths.Count > 0;
    }

    // ── Paste ──

    public async Task<IReadOnlyList<string>> PasteAsync(
        string targetDir,
        Func<FileConflict, CancellationToken, Task<FileConflictDecision>>? conflictResolver = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ToastManager.Show("目标目录不可用", "error");
            return [];
        }

        var isTagTarget = TagPathHelper.IsTagPath(targetDir);
        var isArchiveTarget = ArchivePathHelper.IsArchivePath(targetDir);
        var isRemoteTarget = VirtualPath.IsRemotePath(targetDir);
        var isLocalDirTarget = !isTagTarget && !isArchiveTarget && !isRemoteTarget;

        if (isLocalDirTarget && (IsVirtualOrSentinelPath(targetDir) || !Directory.Exists(targetDir)))
        {
            ToastManager.Show("目标目录不可用", "error");
            return [];
        }

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true } or { IsNetworkPage: true } or { IsDiskManagementPage: true }
            or { IsGitWorkspacePage: true } or { IsSettingsPage: true })
            return [];

        if (isArchiveTarget && fl?.IsArchiveView == true && !CanMutateArchiveTarget(fl, targetDir))
            return [];

        var clipboard = _services?.GetService<IClipboardService>();
        var fileService = _services?.GetService<IFileService>();
        var taskManager = _services?.GetService<IBackgroundTaskManager>();
        var history = _services?.GetService<IFileOperationHistoryService>();

        if (conflictResolver == null)
        {
            // Wait for any pending async archive copy before probing clipboard state.
            if (!_usingInternalClipboardFallback && clipboard?.PendingFileCopy is { } pendingCopy)
            {
                var destination = fl?.ActiveOperationDirectory;
                var search = fl is { IsSearchMode: true } ? fl.SearchQuery : null;
                bool ready;
                try { ready = await pendingCopy.WaitAsync(ct); }
                catch (OperationCanceledException) { throw; }
                catch { return []; }
                if (!ready || !ReferenceEquals(fl, SafeGetActiveList())
                    || destination != fl?.ActiveOperationDirectory
                    || search != (fl is { IsSearchMode: true } ? fl.SearchQuery : null)
                    || (isArchiveTarget && fl?.IsArchiveView == true && !CanMutateArchiveTarget(fl, targetDir)))
                    return [];
            }

            ct.ThrowIfCancellationRequested();

            var pasteKind = !_usingInternalClipboardFallback && clipboard != null
                ? SafeGetPasteKind(clipboard)
                : ClipboardPasteKind.None;

            // Column view image paste targeting a non-root column: FileListViewModel.PasteImageFromClipboardAsync
            // writes to CurrentPath rather than ActiveOperationDirectory, so route directly to targetDir.
            if (pasteKind == ClipboardPasteKind.Image
                && isLocalDirTarget
                && clipboard != null
                && fl != null
                && fl.ViewMode == ViewMode.Column
                && !PathsEqual(targetDir, fl.CurrentPath))
            {
                return await PasteImageDirectAsync(targetDir, fl, clipboard, fileService, history, ct);
            }

            // 1. Prefer real FileListViewModel.PasteAsync whenever active view matches targetDir
            //    and the shared production pipeline is wired (handles tags, ZIP, remote, external files,
            //    images, cloud guards, conflict resolution, queue, history, and column view).
            if (CanDelegateToFileListPaste(fl, clipboard, fileService, targetDir, isTagTarget, isArchiveTarget, isRemoteTarget, isLocalDirTarget, pasteKind))
            {
                return await DelegateToFileListPasteAsync(fl!, targetDir, clipboard!, pasteKind, taskManager, ct);
            }

            // 2. Direct tag target (e.g., headless or targetDir != active view)
            if (isTagTarget)
            {
                return await PasteIntoTagDirectAsync(targetDir, fl, clipboard, ct);
            }

            // 3. Direct archive target
            if (isArchiveTarget)
            {
                return await PasteIntoArchiveDirectAsync(targetDir, fl, clipboard, conflictResolver: null, ct);
            }

            // 4. Direct clipboard image paste
            if (pasteKind == ClipboardPasteKind.Image && clipboard != null)
            {
                return await PasteImageDirectAsync(targetDir, fl, clipboard, fileService, history, ct);
            }

            // 5. Direct shared FileOpsViewModel / CompositeFileService paste (handles local safe replacement,
            //    recursive preflight, directory merge, queue, history, ratings/tags, and remote SFTP
            //    even when targetDir differs from fl.ActiveOperationDirectory or fl is null).
            if (!_usingInternalClipboardFallback
                && clipboard != null
                && (fileService is CompositeFileService { HandlesConflicts: true }
                    || (isRemoteTarget && fileService != null)))
            {
                if (pasteKind == ClipboardPasteKind.ExternalFiles && !TryAdoptExternalFilesSafe(clipboard))
                {
                    ToastManager.Show("剪贴板中的文件不可用", "error");
                    return [];
                }

                var sharedEntry = SafeGetClipboardEntry(clipboard);
                if (sharedEntry == null || sharedEntry.IsEmpty)
                {
                    ToastManager.Show("剪贴板中没有可粘贴的文件", "info");
                    return [];
                }

                return await PasteViaSharedFileOpsAsync(targetDir, fl, clipboard, fileService!, taskManager, history, sharedEntry, ct);
            }

            // 6. Fallback remote paste when remote paths had to be kept in internal clipboard
            if ((isRemoteTarget || (_usingInternalClipboardFallback && _internalClipboardPaths.Any(VirtualPath.IsRemotePath)))
                && fileService != null)
            {
                return await PasteRemoteFallbackAsync(targetDir, fl, fileService, ct);
            }
        }
        else
        {
            if (isTagTarget)
                return await PasteIntoTagDirectAsync(targetDir, fl, clipboard, ct);

            if (isArchiveTarget)
                return await PasteIntoArchiveDirectAsync(targetDir, fl, clipboard, conflictResolver, ct);
        }

        if (!isLocalDirTarget)
        {
            ToastManager.Show("当前位置暂不支持粘贴", "error");
            return [];
        }

        return await ExecuteSafeLocalPasteAsync(targetDir, fl, clipboard, fileService, history, conflictResolver, ct);
    }

    private bool CanDelegateToFileListPaste(
        FileListViewModel? fl,
        IClipboardService? clipboard,
        IFileService? fileService,
        string targetDir,
        bool isTagTarget,
        bool isArchiveTarget,
        bool isRemoteTarget,
        bool isLocalDirTarget,
        ClipboardPasteKind pasteKind)
    {
        if (fl == null || fl.IsBrowseOnly || clipboard == null || _usingInternalClipboardFallback)
            return false;

        // Verify FileListViewModel actually has a clipboard wired with pasteable content.
        if (!fl.HasPasteableContent)
            return false;

        if (SafeGetClipboardEntry(clipboard) is { IsEmpty: false } clipEntry
            && clipEntry.SourcePaths.Any(IsVirtualOrSentinelPath))
            return false;

        if (isTagTarget)
            return fl.IsTagView && PathsEqual(targetDir, fl.CurrentPath);

        if (isArchiveTarget)
            return CanMutateArchiveTarget(fl, targetDir);

        if (fl.IsHomePage || fl.IsCustomWorkspacePage)
            return false;

        if (pasteKind == ClipboardPasteKind.Image)
            return PathsEqual(targetDir, fl.CurrentPath);

        if (isRemoteTarget)
            return PathsEqual(targetDir, fl.ActiveOperationDirectory);

        if (isLocalDirTarget && fileService is CompositeFileService { HandlesConflicts: true })
            return PathsEqual(targetDir, fl.ActiveOperationDirectory);

        return false;
    }

    private async Task<IReadOnlyList<string>> DelegateToFileListPasteAsync(
        FileListViewModel fl,
        string targetDir,
        IClipboardService clipboard,
        ClipboardPasteKind pasteKind,
        IBackgroundTaskManager? taskManager,
        CancellationToken ct)
    {
        var previousResult = fl.FileOps.LastOperationResult;
        var previousStatus = fl.StatusText;
        var preEntryPaths = SafeGetClipboardEntry(clipboard)?.SourcePaths.ToArray() ?? [];
        var wasCut = SafeGetClipboardEntry(clipboard)?.Operation == ClipboardOperation.Cut;
        var previousSelected = fl.SelectedEntries.Select(e => e.FullPath).ToHashSet(StringComparer.Ordinal);

        using var cancelBridge = BindCancellationToTaskManager(taskManager, fl.TaskOriginId, ct);

        await fl.PasteAsync();
        ct.ThrowIfCancellationRequested();

        IReadOnlyList<string> completed = [];
        var opResult = !ReferenceEquals(fl.FileOps.LastOperationResult, previousResult)
            ? fl.FileOps.LastOperationResult
            : null;

        if (opResult is { CompletedPaths.Count: > 0 })
        {
            completed = opResult.CompletedPaths;
        }
        else if (fl.IsTagView)
        {
            var tagSelected = fl.SelectedEntries.Select(e => e.FullPath).ToArray();
            if (tagSelected.Length > 0 && !tagSelected.All(previousSelected.Contains))
                completed = tagSelected;
            else if (fl.StatusText != previousStatus)
            {
                var postEntryPaths = SafeGetClipboardEntry(clipboard)?.SourcePaths.ToArray() ?? [];
                completed = preEntryPaths.Length > 0 ? preEntryPaths : postEntryPaths;
            }
        }
        else if (fl.IsArchiveView || pasteKind == ClipboardPasteKind.Image)
        {
            var newSelected = fl.SelectedEntries
                .Select(e => e.FullPath)
                .Where(p => !previousSelected.Contains(p))
                .ToArray();
            if (newSelected.Length > 0)
                completed = newSelected;
        }

        if (completed.Count > 0)
        {
            _onDirectoryMutated?.Invoke(targetDir);
            _onSelectPath?.Invoke(completed[^1]);
            ToastManager.Show(
                fl.IsTagView
                    ? (string.IsNullOrWhiteSpace(fl.StatusText) ? $"已更新 {completed.Count} 项标签" : fl.StatusText)
                    : (wasCut ? $"已移动 {completed.Count} 项" : $"已粘贴 {completed.Count} 项"),
                opResult is { Warnings.Count: > 0 } ? "warning" : "success");
        }
        else if (!string.Equals(fl.StatusText, previousStatus, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(fl.StatusText))
        {
            var isError = fl.StatusText.Contains("失败", StringComparison.Ordinal)
                || fl.StatusText.Contains("无法", StringComparison.Ordinal)
                || fl.StatusText.Contains("未完整", StringComparison.Ordinal);
            ToastManager.Show(fl.StatusText, isError ? "error" : "info");
        }

        _onInvalidate?.Invoke();
        return completed;
    }

    private async Task<IReadOnlyList<string>> PasteViaSharedFileOpsAsync(
        string targetDir,
        FileListViewModel? fl,
        IClipboardService clipboard,
        IFileService fileService,
        IBackgroundTaskManager? taskManager,
        IFileOperationHistoryService? history,
        ClipboardEntry entry,
        CancellationToken ct)
    {
        if (entry.SourcePaths.Any(IsVirtualOrSentinelPath))
            return [];

        var isMove = entry.Operation == ClipboardOperation.Cut;
        var fileOps = fl?.FileOps ?? new FileOpsViewModel(
            clipboard,
            fileService,
            taskManager,
            _services?.GetService<IDirectoryChangeNotifier>(),
            _services?.GetService<IAiTagService>(),
            _services?.GetService<IPinnedFolderService>(),
            history,
            _services?.GetService<IFileTagService>());

        var originId = fileOps.TaskOriginId ?? Guid.NewGuid();
        if (fileOps.TaskOriginId == null)
            fileOps.TaskOriginId = originId;

        FileOperationResult? result = null;
        using var cancelBridge = BindCancellationToTaskManager(taskManager, originId, ct);

        try
        {
            await fileOps.PasteAsync(targetDir, onResult: r => result = r).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (result is { CompletedPaths.Count: > 0 })
            {
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                _onInvalidate?.Invoke();
            }
            throw;
        }
        catch (Exception ex)
        {
            if (result is { CompletedPaths.Count: > 0 })
            {
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                _onSelectPath?.Invoke(result.CompletedPaths[^1]);
                _onInvalidate?.Invoke();
            }
            var accessPromptTriggered = false;
            var fallbackDir = DirectoryPermissionCoordinator.ExtractDeniedPath(ex, ex.Message) ?? targetDir;
            HandleOperationException(ex, "粘贴失败", fallbackDir, SafeRefreshAsync, ref accessPromptTriggered);
            return result?.CompletedPaths ?? [];
        }

        ct.ThrowIfCancellationRequested();

        var completed = result?.CompletedPaths ?? [];
        if (completed.Count > 0)
        {
            ToastManager.Show(
                isMove ? $"已移动 {completed.Count} 项" : $"已粘贴 {completed.Count} 项",
                result is { Warnings.Count: > 0 } ? "warning" : "success");
            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(completed[^1]);
            _onInvalidate?.Invoke();
        }
        else if (result is { Warnings.Count: > 0 })
        {
            ToastManager.Show(string.Join("；", result.Warnings), "warning");
        }

        return completed;
    }

    private async Task<IReadOnlyList<string>> PasteImageDirectAsync(
        string targetDir,
        FileListViewModel? fl,
        IClipboardService clipboard,
        IFileService? fileService,
        IFileOperationHistoryService? history,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ClipboardImageData? image = null;
        try { image = clipboard.ReadExternalImage(); }
        catch { }

        if (image == null || image.Bytes.Length == 0)
        {
            ToastManager.Show("无法读取剪贴板中的图片", "error");
            return [];
        }

        string? createdPath = null;
        try
        {
            if (fl != null)
            {
                string? createdName = null;
                await fl.FileOps.PasteImageAsync(
                    targetDir,
                    image,
                    setStatus: null,
                    refreshCallback: async name =>
                    {
                        createdName = name;
                        await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                    });
                if (!string.IsNullOrEmpty(createdName))
                {
                    createdPath = fileService != null
                        ? fileService.CombinePath(targetDir, createdName)
                        : Path.Combine(targetDir, createdName);
                }
            }
            else if (fileService != null)
            {
                var fileName = $"图片 {DateTime.Now:yyyy-MM-dd HH.mm.ss}{image.Extension}";
                createdPath = await fileService.CreateFileWithContentAsync(targetDir, fileName, image.Bytes).ConfigureAwait(false);
                if (fileService is not CompositeFileService)
                {
                    var snapshot = CaptureSnapshotSafe(createdPath, content: true, ct);
                    PushLocalUndoStep(new UndoCreateStep(createdPath, IsDirectory: false, snapshot));
                }
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            }
            else
            {
                var preferred = Path.Combine(targetDir, $"图片 {DateTime.Now:yyyy-MM-dd HH.mm.ss}{image.Extension}");
                createdPath = await NewFileWriter.WriteAsync(
                    preferred,
                    (stream, token) => stream.WriteAsync(image.Bytes, token).AsTask(),
                    ct).ConfigureAwait(false);
                var snapshot = CaptureSnapshotSafe(createdPath, content: true, ct);
                PushLocalUndoStep(new UndoCreateStep(createdPath, IsDirectory: false, snapshot));
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var accessPromptTriggered = false;
            HandleOperationException(ex, "粘贴图片失败", targetDir, SafeRefreshAsync, ref accessPromptTriggered);
            return [];
        }

        if (string.IsNullOrEmpty(createdPath))
            return [];

        ToastManager.Show($"已粘贴图片“{Path.GetFileName(createdPath)}”", "success");
        _onSelectPath?.Invoke(createdPath);
        _onInvalidate?.Invoke();
        return [createdPath];
    }

    private async Task<IReadOnlyList<string>> PasteIntoTagDirectAsync(
        string targetDir,
        FileListViewModel? fl,
        IClipboardService? clipboard,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tagService = _services?.GetService<IFileTagService>();
        if (tagService == null || !TagPathHelper.TryParse(targetDir, out var targetTag))
        {
            ToastManager.Show("标签服务不可用", "error");
            return [];
        }

        var (paths, isMove, sourceTag, adoptedEntry) = ResolveClipboardPathsForDirectUse(clipboard);
        if (paths.Count == 0)
        {
            ToastManager.Show("剪贴板中没有可粘贴的文件", "info");
            return [];
        }

        if (isMove && sourceTag != null && string.Equals(sourceTag.Name, targetTag.Name, StringComparison.OrdinalIgnoreCase))
            return [];

        try
        {
            var result = isMove && sourceTag != null
                ? await tagService.MoveTagMembershipAsync(paths, sourceTag, targetTag, ct).ConfigureAwait(false)
                : await tagService.SetTagAsync(paths, targetTag, true, ct).ConfigureAwait(false);

            if (isMove)
            {
                if (adoptedEntry != null && clipboard != null)
                {
                    foreach (var p in paths) adoptedEntry.SourcePaths.Remove(p);
                    if (adoptedEntry.IsEmpty && ReferenceEquals(SafeGetClipboardEntry(clipboard), adoptedEntry))
                        try { clipboard.Clear(); } catch { }
                }
                if (_usingInternalClipboardFallback)
                    ClearInternalClipboard();
                if (fl != null)
                    fl.CutPaths.ExceptWith(paths);
            }

            ToastManager.Show(
                result.PendingFiles > 0
                    ? $"标签已保存，{result.PendingFiles} 个文件等待同步 Finder"
                    : $"已添加标签“{targetTag.DisplayName}”",
                "success");
            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(paths[^1]);
            _onInvalidate?.Invoke();
            return paths;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            ToastManager.Show($"标签操作失败：{ex.Message}", "error");
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> PasteIntoArchiveDirectAsync(
        string targetDir,
        FileListViewModel? fl,
        IClipboardService? clipboard,
        Func<FileConflict, CancellationToken, Task<FileConflictDecision>>? conflictResolver,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (fl?.IsArchiveView == true && !CanMutateArchiveTarget(fl, targetDir))
            return [];

        var (archivePath, internalPath) = ArchivePathHelper.Parse(targetDir);
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
        {
            ToastManager.Show("目标压缩包不可用", "error");
            return [];
        }

        // An explicit ZIP target outside the active archive pane remains supported, but must be probed.
        if (fl?.IsArchiveView != true && (!ZipMutationService.IsCandidate(archivePath) || ZipMutationService.Probe(archivePath) == null))
            return [];

        var dirPrefix = internalPath ?? string.Empty;
        if (dirPrefix.Length > 0 && !dirPrefix.EndsWith('/'))
            dirPrefix += "/";

        var pasteKind = !_usingInternalClipboardFallback && clipboard != null
            ? SafeGetPasteKind(clipboard)
            : ClipboardPasteKind.None;

        if (pasteKind == ClipboardPasteKind.Image && clipboard != null)
        {
            ClipboardImageData? image = null;
            try { image = clipboard.ReadExternalImage(); }
            catch { }
            if (image == null || image.Bytes.Length == 0)
            {
                ToastManager.Show("无法读取剪贴板中的图片", "error");
                return [];
            }

            try
            {
                var name = $"{LocalizationText.Get("archive.new_image_name")} {DateTime.Now:yyyy-MM-dd HH.mm.ss}{image.Extension}";
                var key = await ZipMutationService.CreateAsync(archivePath, dirPrefix, name, image.Bytes, folder: false, ct, null).ConfigureAwait(false);
                var created = ArchivePathHelper.Build(archivePath, key);
                ToastManager.Show($"已粘贴图片“{name}”", "success");
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                _onSelectPath?.Invoke(created);
                _onInvalidate?.Invoke();
                return [created];
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                ToastManager.Show($"写入压缩包失败：{ex.Message}", "error");
                return [];
            }
        }

        var (rawPaths, _, _, _) = ResolveClipboardPathsForDirectUse(clipboard);
        var paths = rawPaths
            .Where(p => !IsVirtualOrSentinelPath(p) && !VirtualPath.IsRemotePath(p) && Path.IsPathFullyQualified(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths.Count == 0)
        {
            ToastManager.Show("剪贴板中没有可粘贴的文件", "info");
            return [];
        }

        IFileConflictResolver? resolver = conflictResolver != null
            ? new DelegateConflictResolver(conflictResolver)
            : _services?.GetService<IFileConflictResolver>();

        try
        {
            var added = await ZipMutationService.AddAsync(archivePath, dirPrefix, paths, resolver, ct, null).ConfigureAwait(false);
            if (added.Count > 0)
            {
                ToastManager.Show($"已添加到压缩包：{added.Count} 项", "success");
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                _onSelectPath?.Invoke(added[^1]);
                _onInvalidate?.Invoke();
            }
            return added;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            ToastManager.Show($"写入压缩包失败：{ex.Message}", "error");
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> PasteRemoteFallbackAsync(
        string targetDir,
        FileListViewModel? fl,
        IFileService fileService,
        CancellationToken ct)
    {
        var sourcePaths = _internalClipboardPaths.ToArray();
        var isMove = _internalClipboardIsCut;
        if (sourcePaths.Length == 0) return [];

        var completed = new List<string>();
        var movedSources = new HashSet<string>(StringComparer.Ordinal);
        var accessPromptTriggered = false;

        foreach (var src in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(src) || IsVirtualOrSentinelPath(src)) continue;
            try
            {
                string output;
                if (isMove)
                {
                    await fileService.MoveAsync(src, targetDir, overwrite: false).ConfigureAwait(false);
                    output = fileService.CombinePath(targetDir, Path.GetFileName(src.TrimEnd('/', '\\')));
                    if (!await fileService.ExistsAsync(src).ConfigureAwait(false))
                        movedSources.Add(src);
                }
                else
                {
                    output = await fileService.CopyWithProgressAsync(src, targetDir, null, ct).ConfigureAwait(false);
                }
                completed.Add(output);
            }
            catch (OperationCanceledException)
            {
                ConsumeInternalMovedSources(movedSources, fl);
                if (completed.Count > 0)
                    await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                HandleOperationException(ex, $"粘贴失败：{Path.GetFileName(src)}", targetDir, SafeRefreshAsync, ref accessPromptTriggered);
            }
        }

        if (isMove && movedSources.Count > 0)
            ConsumeInternalMovedSources(movedSources, fl);

        if (completed.Count > 0)
        {
            ToastManager.Show(isMove ? $"已移动 {completed.Count} 项" : $"已粘贴 {completed.Count} 项", "success");
            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(completed[^1]);
            _onInvalidate?.Invoke();
        }

        return completed;
    }

    // ── Failure-Safe Local Fallback Engine ──

    private async Task<IReadOnlyList<string>> ExecuteSafeLocalPasteAsync(
        string targetDir,
        FileListViewModel? fl,
        IClipboardService? clipboard,
        IFileService? fileService,
        IFileOperationHistoryService? history,
        Func<FileConflict, CancellationToken, Task<FileConflictDecision>>? conflictResolver,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Handle pending async copy & clipboard images even in local fallback mode.
        if (!_usingInternalClipboardFallback && clipboard != null)
        {
            if (clipboard.PendingFileCopy is { } pendingCopy)
            {
                bool ready;
                try { ready = await pendingCopy.WaitAsync(ct); }
                catch (OperationCanceledException) { throw; }
                catch { return []; }
                if (!ready) return [];
            }

            var kind = SafeGetPasteKind(clipboard);
            if (kind == ClipboardPasteKind.Image)
                return await PasteImageDirectAsync(targetDir, fl, clipboard, fileService, history, ct);
        }

        var (sourcePaths, isMove, _, clipboardEntry) = ResolveClipboardPathsForDirectUse(clipboard);
        if (sourcePaths.Count == 0)
        {
            ToastManager.Show("剪贴板中没有可粘贴的文件", "info");
            return [];
        }

        var fullTargetDir = Path.GetFullPath(targetDir);
        var comparer = RenameNameComparer.ForDirectory(fullTargetDir);
        var effectiveResolver = conflictResolver;
        if (effectiveResolver == null && _services?.GetService<IFileConflictResolver>() is { } resolver)
            effectiveResolver = resolver.ResolveAsync;

        // ── Phase 1: Recursive Preflight Scan (Zero mutations) ──
        var originals = new Dictionary<string, TargetSnapshot?>(comparer);
        var scannedRoots = new List<InventoryNode>();
        var seenSources = new HashSet<string>(StringComparer.Ordinal);

        foreach (var rawSrc in sourcePaths)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(rawSrc) || IsVirtualOrSentinelPath(rawSrc) || VirtualPath.IsRemotePath(rawSrc)) continue;

            var fullSrc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawSrc));
            if (!seenSources.Add(fullSrc)) continue;
            if (!EntryExists(fullSrc)) continue;

            var name = Path.GetFileName(fullSrc);
            if (string.IsNullOrEmpty(name)) continue;

            var isDir = Directory.Exists(fullSrc);
            var isSymlink = TryGetLinkTarget(fullSrc) != null;
            if (isDir && !isSymlink && IsSameOrSubdirectory(fullSrc, fullTargetDir))
            {
                ToastManager.Show($"无法将“{name}”粘贴到其自身或其子文件夹中", "warning");
                continue;
            }

            var expectedDest = Path.Combine(fullTargetDir, name);
            var rootNode = ScanInventoryNode(fullSrc, expectedDest, originals, ct);
            scannedRoots.Add(rootNode);
        }

        if (scannedRoots.Count == 0)
            return [];

        // ── Phase 2: Recursive Conflict Resolution & Projection (Zero mutations) ──
        FileConflictDecision? applyToRemaining = null;
        var projected = new Dictionary<string, InventoryNode>(comparer);
        var plannedRoots = new List<PlannedNode>(scannedRoots.Count);

        async Task<PlannedNode> PlanNodeAsync(InventoryNode node, string candidateTarget)
        {
            ct.ThrowIfCancellationRequested();

            var sameEntry = IsSameLocalEntrySafe(node.FullPath, candidateTarget, comparer);
            if (sameEntry)
            {
                if (isMove)
                    return new PlannedNode(node, candidateTarget, PlannedActionKind.NoOp, null, fromBatch: false);

                var duplicatePath = BuildDuplicatePath(node.FullPath, projected);
                var dupPlan = new PlannedNode(node, duplicatePath, PlannedActionKind.CreateNew, null, fromBatch: false);
                ReserveProjectedTree(node, duplicatePath, projected);
                return dupPlan;
            }

            var fromBatch = projected.TryGetValue(candidateTarget, out var priorNode);
            TargetSnapshot? originalSnapshot = null;
            if (!fromBatch)
            {
                if (!originals.TryGetValue(candidateTarget, out originalSnapshot))
                {
                    originalSnapshot = CaptureTargetSnapshot(candidateTarget, ct);
                    originals[candidateTarget] = originalSnapshot;
                }
            }

            var hasConflict = fromBatch || originalSnapshot != null;
            if (hasConflict)
            {
                var existingIsDir = fromBatch ? priorNode!.IsDirectory : originalSnapshot!.IsDirectory;
                var existingIsSymlink = fromBatch ? priorNode!.IsSymbolicLink : originalSnapshot!.IsSymbolicLink;
                var existingLastModUtc = fromBatch ? priorNode!.LastModifiedUtc : originalSnapshot!.LastModifiedUtc;

                var decision = applyToRemaining;
                // Never silently apply Replace/ReplaceOlder across a file<->directory type mismatch.
                if (decision != null
                    && node.IsDirectory != existingIsDir
                    && decision.Action is FileConflictAction.Replace or FileConflictAction.ReplaceOlder)
                {
                    decision = null;
                }

                if (decision == null)
                {
                    var destEntry = fromBatch
                        ? CreateEntryFromNode(priorNode!, candidateTarget)
                        : CreateEntryFromSnapshot(originalSnapshot!);
                    var conflict = new FileConflict(
                        CreateEntryFromNode(node, node.FullPath),
                        destEntry,
                        isMove,
                        IsRemote: false);

                    if (effectiveResolver != null)
                    {
                        decision = await effectiveResolver(conflict, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                    }
                    else
                    {
                        decision = new FileConflictDecision(FileConflictAction.KeepBoth, false);
                    }

                    if (decision.ApplyToRemaining)
                        applyToRemaining = decision;
                }

                var action = decision.Action;
                if (action == FileConflictAction.ReplaceOlder)
                {
                    if (node.IsDirectory != existingIsDir)
                        action = FileConflictAction.Skip;
                    else if (!node.IsDirectory && node.LastModifiedUtc <= existingLastModUtc)
                        action = FileConflictAction.Skip;
                }

                switch (action)
                {
                    case FileConflictAction.Skip:
                        return new PlannedNode(node, candidateTarget, PlannedActionKind.Skip, originalSnapshot, fromBatch);

                    case FileConflictAction.KeepBoth:
                    {
                        var parentDir = Path.GetDirectoryName(candidateTarget) ?? fullTargetDir;
                        var uniquePath = GetUniquePath(parentDir, node.Name, projected);
                        var keepPlan = new PlannedNode(node, uniquePath, PlannedActionKind.CreateNew, null, fromBatch: false);
                        ReserveProjectedTree(node, uniquePath, projected);
                        return keepPlan;
                    }

                    case FileConflictAction.Replace:
                    case FileConflictAction.ReplaceOlder:
                    {
                        if (node.IsDirectory && existingIsDir && !node.IsSymbolicLink && !existingIsSymlink)
                        {
                            var mergePlan = new PlannedNode(node, candidateTarget, PlannedActionKind.MergeDirectory, originalSnapshot, fromBatch);
                            projected[candidateTarget] = node;
                            foreach (var child in node.Children)
                            {
                                var childTarget = Path.Combine(candidateTarget, child.Name);
                                mergePlan.Children.Add(await PlanNodeAsync(child, childTarget).ConfigureAwait(false));
                            }
                            return mergePlan;
                        }

                        var replacePlan = new PlannedNode(node, candidateTarget, PlannedActionKind.Replace, originalSnapshot, fromBatch);
                        ReserveProjectedTree(node, candidateTarget, projected);
                        return replacePlan;
                    }
                }
            }

            var createPlan = new PlannedNode(node, candidateTarget, PlannedActionKind.CreateNew, null, fromBatch: false);
            ReserveProjectedTree(node, candidateTarget, projected);
            return createPlan;
        }

        foreach (var root in scannedRoots)
        {
            var planned = await PlanNodeAsync(root, Path.Combine(fullTargetDir, root.Name)).ConfigureAwait(false);
            plannedRoots.Add(planned);
        }

        // ── Phase 3: Post-Preflight Verification (Zero mutations yet) ──
        var accessPromptTriggered = false;
        try
        {
            VerifyPlanBeforeExecution(plannedRoots, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var fallbackDir = DirectoryPermissionCoordinator.ExtractDeniedPath(ex, ex.Message) ?? targetDir;
            HandleOperationException(ex, "粘贴预检失败", fallbackDir, SafeRefreshAsync, ref accessPromptTriggered);
            return [];
        }

        // ── Phase 4: Atomic Safe Execution ──
        var createdOrMoved = new List<string>();
        var undoSteps = new List<UndoStep>();
        var completedMoveSources = new HashSet<string>(StringComparer.Ordinal);

        try
        {
            foreach (var rootPlan in plannedRoots)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var outcome = ExecutePlannedNode(rootPlan, isMove, createdOrMoved, undoSteps, ct);
                    if (isMove && outcome.SourceFullyConsumed)
                        completedMoveSources.Add(rootPlan.Source.FullPath);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    var fallbackDir = DirectoryPermissionCoordinator.ExtractDeniedPath(ex, ex.Message) ?? targetDir;
                    HandleOperationException(
                        ex,
                        $"操作失败：{rootPlan.Source.Name}",
                        fallbackDir,
                        createdOrMoved.Count == 0
                            ? () => PasteAsync(targetDir, conflictResolver, ct)
                            : SafeRefreshAsync,
                        ref accessPromptTriggered);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Commit undo for anything already completed before cancellation, consume only completed moves,
            // leave remaining items untouched, and propagate cancellation so the whole batch stops.
            if (undoSteps.Count > 0)
                PushLocalUndoSteps(undoSteps);

            if (isMove && completedMoveSources.Count > 0)
                ConsumeMovedSourcesAfterLocalPaste(completedMoveSources, clipboard, clipboardEntry, fl);

            if (createdOrMoved.Count > 0)
            {
                await SafeRefreshAsync(targetDir).ConfigureAwait(false);
                _onInvalidate?.Invoke();
            }

            throw;
        }

        // ── Phase 5: Single Non-Duplicating Undo & Clipboard Consumption ──
        if (undoSteps.Count > 0)
            PushLocalUndoSteps(undoSteps);

        if (isMove && completedMoveSources.Count > 0)
            ConsumeMovedSourcesAfterLocalPaste(completedMoveSources, clipboard, clipboardEntry, fl);

        if (createdOrMoved.Count > 0)
        {
            ToastManager.Show(
                isMove
                    ? $"已移动 {createdOrMoved.Count} 项"
                    : $"已粘贴 {createdOrMoved.Count} 项",
                "success");
            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(createdOrMoved[^1]);
            _onInvalidate?.Invoke();
        }

        return createdOrMoved;
    }

    private readonly record struct ExecutionOutcome(bool AnyMutated, bool SourceFullyConsumed, bool HadSkipOrFailure);

    private ExecutionOutcome ExecutePlannedNode(
        PlannedNode plan,
        bool isMove,
        List<string> createdOrMoved,
        List<UndoStep> undoSteps,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        switch (plan.Action)
        {
            case PlannedActionKind.NoOp:
                return new ExecutionOutcome(AnyMutated: false, SourceFullyConsumed: false, HadSkipOrFailure: false);

            case PlannedActionKind.Skip:
                return new ExecutionOutcome(AnyMutated: false, SourceFullyConsumed: false, HadSkipOrFailure: true);

            case PlannedActionKind.CreateNew:
                ExecuteCreateNew(plan, isMove, undoSteps, ct);
                createdOrMoved.Add(plan.TargetPath);
                return new ExecutionOutcome(AnyMutated: true, SourceFullyConsumed: isMove && !EntryExists(plan.Source.FullPath), HadSkipOrFailure: false);

            case PlannedActionKind.Replace:
                ExecuteSafeReplace(plan, isMove, undoSteps, ct);
                createdOrMoved.Add(plan.TargetPath);
                return new ExecutionOutcome(AnyMutated: true, SourceFullyConsumed: isMove && !EntryExists(plan.Source.FullPath), HadSkipOrFailure: false);

            case PlannedActionKind.MergeDirectory:
                return ExecuteMergeDirectory(plan, isMove, createdOrMoved, undoSteps, ct);

            default:
                return new ExecutionOutcome(false, false, false);
        }
    }

    private void ExecuteCreateNew(
        PlannedNode plan,
        bool isMove,
        List<UndoStep> undoSteps,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var src = plan.Source.FullPath;
        var target = plan.TargetPath;
        VerifySourceMatchesNode(plan.Source, ct);
        if (EntryExists(target))
            throw new IOException($"目标位置已存在同名项目：{target}");

        EnsureParentDirectory(target);

        if (isMove && TrySameVolumeExclusiveMove(src, target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink))
        {
            var snapshot = CaptureSnapshotSafe(target, content: false, ct);
            undoSteps.Add(new UndoMoveStep(src, target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink, snapshot));
            return;
        }

        // Staged copy + exclusive publish so a failure or cancellation never leaves a partial user-visible target.
        var parentDir = Path.GetDirectoryName(target)!;
        var stagingRoot = Path.Combine(parentDir, $".MacExplorer-paste-{Guid.NewGuid():N}.fkfinder-tmp");
        var stagedPath = Path.Combine(stagingRoot, Path.GetFileName(target));
        var published = false;
        try
        {
            Directory.CreateDirectory(stagingRoot);
            CopyNodeRecursive(plan.Source, stagedPath, ct);
            if (isMove)
                VerifyCopiedTreeMatchesSource(plan.Source, stagedPath, ct);

            ct.ThrowIfCancellationRequested();
            if (BeforeLocalPublishHookForTests?.Invoke(stagedPath, target) is { } injectedError)
                throw injectedError;

            if (!TryPublishExclusive(stagedPath, target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink))
                throw new IOException($"目标位置已发生变化：{target}");
            published = true;

            var targetSnapshot = CaptureSnapshotSafe(target, content: true, ct);

            if (!isMove)
            {
                undoSteps.Add(new UndoCreateStep(target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink, targetSnapshot));
                return;
            }

            // Cross-volume move: target is published; now verify and delete source safely.
            AfterReplacementPublishedBeforeSourceDeleteHookForTests?.Invoke(src, target);
            VerifySourceTreeStillMatchesDestination(plan.Source, target, ct);

            var deletedAnySource = false;
            try
            {
                DeleteVerifiedSourceTreeBottomUp(plan.Source, target, ref deletedAnySource, ct);
            }
            catch
            {
                // If no source item was deleted yet, destination can still be safely undone as a copy.
                // Once any source item is deleted, never record a copy-undo that would destroy the only remaining copy.
                if (!deletedAnySource)
                    undoSteps.Add(new UndoCreateStep(target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink, targetSnapshot));
                throw;
            }

            undoSteps.Add(new UndoMoveStep(src, target, plan.Source.IsDirectory && !plan.Source.IsSymbolicLink, CaptureSnapshotSafe(target, content: false, ct)));
        }
        finally
        {
            TryDeleteTempDirectory(stagingRoot);
            _ = published;
        }
    }

    private void ExecuteSafeReplace(
        PlannedNode plan,
        bool isMove,
        List<UndoStep> undoSteps,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var src = plan.Source.FullPath;
        var target = plan.TargetPath;

        VerifySourceMatchesNode(plan.Source, ct);
        if (!plan.FromBatch)
        {
            var currentTarget = CaptureTargetSnapshot(target, ct);
            if (!SnapshotsMatch(plan.ExpectedTarget, currentTarget))
                throw new IOException($"目标位置已发生变化：{target}");
        }

        var originalSnapshot = FileIdentitySnapshot.Capture(target, content: true, ct)
            ?? throw new IOException($"目标位置已发生变化：{target}");

        var parentDir = Path.GetDirectoryName(target)!;
        var replaceRoot = Path.Combine(parentDir, $".MacExplorer-replace-{Guid.NewGuid():N}.fkfinder-tmp");
        var incomingDir = Path.Combine(replaceRoot, "incoming");
        var backupDir = Path.Combine(replaceRoot, "previous");
        var stagedPath = Path.Combine(incomingDir, Path.GetFileName(target));
        var backupPath = Path.Combine(backupDir, Path.GetFileName(target));

        var committed = false;
        var backedUp = false;

        try
        {
            Directory.CreateDirectory(incomingDir);
            Directory.CreateDirectory(backupDir);

            // 1. Stage incoming copy without touching existing target.
            CopyNodeRecursive(plan.Source, stagedPath, ct);
            if (isMove)
                VerifyCopiedTreeMatchesSource(plan.Source, stagedPath, ct);

            var publishedSnapshot = FileIdentitySnapshot.Capture(stagedPath, content: true, ct)
                ?? throw new IOException($"暂存项目已发生变化：{stagedPath}");

            ct.ThrowIfCancellationRequested();

            // 2. Re-check target hasn't been modified while staging ran.
            if (FileIdentitySnapshot.Capture(target, content: true, ct) != originalSnapshot)
                throw new IOException($"目标位置已发生变化：{target}");

            // 3. Move original target to backup, then atomically swap staged into target (rollback on failure).
            CompositeFileService.MoveOwnedPath(target, backupPath);
            backedUp = true;
            try
            {
                if (BeforeLocalPublishHookForTests?.Invoke(stagedPath, target) is { } injectedError)
                    throw injectedError;
                CompositeFileService.MoveOwnedPath(stagedPath, target);
            }
            catch
            {
                if (!EntryExists(target) && EntryExists(backupPath))
                {
                    CompositeFileService.MoveOwnedPath(backupPath, target);
                    backedUp = false;
                }
                throw;
            }
            committed = true;

            if (!isMove)
            {
                undoSteps.Add(new UndoReplaceStep(
                    SourcePath: string.Empty,
                    TargetPath: target,
                    BackupPath: backupPath,
                    BackupRoot: replaceRoot,
                    IsMove: false,
                    TargetSnapshot: publishedSnapshot,
                    BackupSnapshot: originalSnapshot));
                return;
            }

            // 4. Move replacement: re-check source after publication before deleting any source item.
            AfterReplacementPublishedBeforeSourceDeleteHookForTests?.Invoke(src, target);
            try
            {
                VerifySourceTreeStillMatchesDestination(plan.Source, target, ct);
            }
            catch
            {
                // Source changed before any deletion happened: destination is a published copy, so undo
                // can still restore the original target while keeping the modified source untouched.
                undoSteps.Add(new UndoReplaceStep(
                    SourcePath: string.Empty,
                    TargetPath: target,
                    BackupPath: backupPath,
                    BackupRoot: replaceRoot,
                    IsMove: false,
                    TargetSnapshot: publishedSnapshot,
                    BackupSnapshot: originalSnapshot));
                throw;
            }

            var deletedAnySource = false;
            try
            {
                DeleteVerifiedSourceTreeBottomUp(plan.Source, target, ref deletedAnySource, ct);
            }
            catch
            {
                // Once any source entry has been deleted, never register a copy-style undo that
                // would discard the only remaining copy at target. Preserve target, remaining source, and backup.
                if (!deletedAnySource)
                {
                    undoSteps.Add(new UndoReplaceStep(
                        SourcePath: string.Empty,
                        TargetPath: target,
                        BackupPath: backupPath,
                        BackupRoot: replaceRoot,
                        IsMove: false,
                        TargetSnapshot: publishedSnapshot,
                        BackupSnapshot: originalSnapshot));
                }
                throw;
            }

            undoSteps.Add(new UndoReplaceStep(
                SourcePath: src,
                TargetPath: target,
                BackupPath: backupPath,
                BackupRoot: replaceRoot,
                IsMove: true,
                TargetSnapshot: publishedSnapshot,
                BackupSnapshot: originalSnapshot));
        }
        finally
        {
            if (!committed && !backedUp)
                TryDeleteTempDirectory(replaceRoot);
        }
    }

    private ExecutionOutcome ExecuteMergeDirectory(
        PlannedNode plan,
        bool isMove,
        List<string> createdOrMoved,
        List<UndoStep> undoSteps,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var src = plan.Source.FullPath;
        var target = plan.TargetPath;

        if (!Directory.Exists(target) || TryGetLinkTarget(target) != null)
            throw new IOException($"目标文件夹已发生变化：{target}");

        var anyMutated = false;
        var anySkippedOrFailed = false;

        foreach (var child in plan.Children)
        {
            ct.ThrowIfCancellationRequested();
            var childOutcome = ExecutePlannedNode(child, isMove, createdOrMoved, undoSteps, ct);
            if (childOutcome.AnyMutated) anyMutated = true;
            if (childOutcome.HadSkipOrFailure) anySkippedOrFailed = true;
        }

        var sourceConsumed = false;
        if (isMove && !anySkippedOrFailed)
        {
            ct.ThrowIfCancellationRequested();
            BeforeDeleteSourceEntryHookForTests?.Invoke(src);
            // Non-recursive delete guarantees any late file created in source during merge is preserved.
            Directory.Delete(src, recursive: false);
            undoSteps.Add(new UndoRemoveEmptyDirectoryStep(src));
            sourceConsumed = true;
        }

        return new ExecutionOutcome(anyMutated, sourceConsumed, anySkippedOrFailed);
    }

    // ── Duplicate ──

    public async Task<IReadOnlyList<string>> DuplicateSelectedAsync(IReadOnlyList<FileSystemEntry> items)
    {
        if (items == null || items.Count == 0) return [];

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true } or { IsArchiveView: true })
            return [];

        var created = new List<string>();
        var undoSteps = new List<UndoStep>();
        var accessPromptTriggered = false;

        foreach (var item in items)
        {
            if (item == null || item.IsVirtual) continue;
            var src = item.FullPath;
            if (string.IsNullOrWhiteSpace(src) || IsVirtualOrSentinelPath(src) || VirtualPath.IsRemotePath(src))
                continue;
            var isDir = Directory.Exists(src);
            var isFile = !isDir && File.Exists(src);
            if (!isDir && !isFile) continue;

            var destPath = BuildDuplicatePath(src);
            try
            {
                CopyPath(src, destPath, isDir);
                created.Add(destPath);
                undoSteps.Add(new UndoCreateStep(destPath, isDir, CaptureSnapshotSafe(destPath, content: true, CancellationToken.None)));
            }
            catch (Exception ex)
            {
                var fallbackDir = Path.GetDirectoryName(src) ?? SafeGetActiveList()?.CurrentPath;
                HandleOperationException(
                    ex,
                    $"创建副本失败：{item.Name}",
                    fallbackDir,
                    created.Count == 0
                        ? () => DuplicateSelectedAsync(items)
                        : SafeRefreshAsync,
                    ref accessPromptTriggered);
            }
        }

        if (undoSteps.Count > 0)
        {
            PushLocalUndoSteps(undoSteps);
            ToastManager.Show(
                created.Count == 1
                    ? $"已创建副本“{Path.GetFileName(created[0])}”"
                    : $"已创建 {created.Count} 个副本",
                "success");
            await SafeRefreshAsync().ConfigureAwait(false);
            _onSelectPath?.Invoke(created[^1]);
            _onInvalidate?.Invoke();
        }

        return created;
    }

    // ── Delete / Trash ──

    public Task<int> DeleteSelectedAsync(
        IReadOnlyList<FileSystemEntry> items,
        bool confirm = true,
        bool permanent = false)
    {
        if (items == null || items.Count == 0)
            return Task.FromResult(0);

        var candidates = items
            .Where(item => item != null && !string.IsNullOrWhiteSpace(item.FullPath))
            .ToArray();
        if (candidates.Length == 0)
            return Task.FromResult(0);

        var fl = SafeGetActiveList();
        if (fl != null)
        {
            return permanent
                ? DeleteSelectedPermanentlyViaFileListAsync(fl, candidates, confirm)
                : DeleteSelectedViaFileListAsync(fl, candidates, confirm);
        }

        return DeleteSelectedHeadlessAsync(candidates, confirm, permanent);
    }

    private async Task<int> DeleteSelectedViaFileListAsync(
        FileListViewModel fl,
        FileSystemEntry[] items,
        bool confirm)
    {
        if (!TryEnterFileListDelete(fl))
            return 0;

        try
        {
            // Never confirm, cancel, or overwrite an existing confirmation prompt,
            // and honor legacy browse-only / read-only archive guards up front.
            if (fl.IsBrowseOnly || fl.IsDeleteConfirmDialogVisible || (fl.IsArchiveView && !fl.CanModifyArchive))
                return 0;

            var normalizedItems = NormalizeTreeEntriesForDelete(fl, items);
            if (normalizedItems.Length == 0 || ShouldBlockCloudDelete(fl, normalizedItems))
                return 0;

            var isTagView = fl.CurrentTag != null;
            var currentTag = fl.CurrentTag;
            var isArchiveView = fl.IsArchiveView;
            string? activeArchivePath = null;
            if (isArchiveView)
            {
                if (!fl.CanModifyArchive
                    || fl.IsDirectoryLoading
                    || string.IsNullOrWhiteSpace(fl.CurrentArchivePath)
                    || !fl.TryGetZipDestination(null, out var resolvedArchivePath, out _)
                    || !string.Equals(resolvedArchivePath, fl.CurrentArchivePath, StringComparison.Ordinal))
                {
                    return 0;
                }

                activeArchivePath = resolvedArchivePath;

                for (var i = 0; i < normalizedItems.Length; i++)
                {
                    var entryPath = normalizedItems[i].FullPath;
                    if (!ArchivePathHelper.IsArchivePath(entryPath))
                        return 0;
                    var (entryArchivePath, entryInternalPath) = ArchivePathHelper.Parse(entryPath);
                    if (!string.Equals(entryArchivePath, activeArchivePath, StringComparison.Ordinal)
                        || string.IsNullOrWhiteSpace(entryInternalPath))
                    {
                        return 0;
                    }
                }
            }
            else
            {
                if (items.Any(entry => entry != null && !string.IsNullOrWhiteSpace(entry.FullPath)
                    && ArchivePathHelper.IsArchivePath(entry.FullPath)))
                {
                    return 0;
                }

                normalizedItems = normalizedItems
                    .Where(entry => !IsVirtualOrSentinelPath(entry.FullPath))
                    .ToArray();
                if (normalizedItems.Length == 0)
                    return 0;
            }

            var taskManager = _services?.GetService<IBackgroundTaskManager>();
            var beforeTaskIds = CaptureTaskIds(taskManager);
            var existingLocalPaths = CaptureExistingLocalPaths(normalizedItems);
            var previousStatus = fl.StatusText;
            var clearedPreviousStatus = false;

            if (IsDeleteFailureStatus(fl.StatusText) || IsTagFailureStatus(fl.StatusText))
            {
                fl.StatusText = string.Empty;
                clearedPreviousStatus = true;
            }

            // Delegate to shared legacy FileListViewModel.RequestDeleteEntriesAsync
            // (handles tag removal, remote SFTP warning, ZIP revision capture,
            // tree deduplication, cloud blocking, browse-only, ConfirmBeforeTrash,
            // task progress, and undo history).
            await fl.RequestDeleteEntriesAsync(normalizedItems).ConfigureAwait(false);

            if (fl.IsDeleteConfirmDialogVisible)
            {
                var pendingCount = fl.DeleteConfirmItemCount;
                var firstName = fl.DeleteConfirmFirstItemName;
                var includesRemote = fl.DeleteConfirmIncludesRemoteFiles;
                var includesArchive = fl.DeleteConfirmIncludesArchiveEntries;
                var message = BuildDeleteConfirmationMessage(pendingCount, firstName, includesRemote, includesArchive);

                // Never allow confirm: false to silently skip irreversible warnings
                // (remote SFTP delete, ZIP entry mutation, or deleting inside Trash).
                var mustConfirm = confirm || includesRemote || includesArchive || fl.IsTrashActive;
                if (mustConfirm)
                {
                    bool confirmed;
                    try
                    {
                        confirmed = await ConfirmDeletePromptAsync(
                            LocalizationText.Get("ui.374"),
                            message,
                            LocalizationText.Get("ui.006"),
                            LocalizationText.Get("ui.094"),
                            isDanger: true).ConfigureAwait(false);
                    }
                    catch
                    {
                        fl.CancelDeleteConfirmDialog();
                        throw;
                    }

                    if (!confirmed)
                    {
                        fl.CancelDeleteConfirmDialog();
                        if (clearedPreviousStatus && string.IsNullOrEmpty(fl.StatusText))
                            fl.StatusText = previousStatus;
                        return 0;
                    }

                    if (!ReferenceEquals(fl, SafeGetActiveList())
                        || (isArchiveView && (!fl.IsArchiveView || !fl.CanModifyArchive
                            || !string.Equals(fl.CurrentArchivePath, activeArchivePath, StringComparison.Ordinal))))
                    {
                        fl.CancelDeleteConfirmDialog();
                        return 0;
                    }
                }

                beforeTaskIds = CaptureTaskIds(taskManager);
                existingLocalPaths = CaptureExistingLocalPaths(normalizedItems);
                if (IsDeleteFailureStatus(fl.StatusText))
                    fl.StatusText = string.Empty;

                await fl.ConfirmDeleteSelectedAsync().ConfigureAwait(false);
                return FinalizeFileListDeleteResult(
                    fl,
                    normalizedItems,
                    existingLocalPaths,
                    isArchiveView || includesArchive,
                    includesRemote,
                    taskManager,
                    beforeTaskIds);
            }

            if (isTagView)
            {
                if (fl.FileTagService == null)
                    return 0;

                if (IsTagFailureStatus(fl.StatusText))
                {
                    ToastManager.Show(fl.StatusText, "error");
                    return 0;
                }

                ToastManager.Show(
                    string.IsNullOrWhiteSpace(fl.StatusText)
                        ? LocalizationText.Get("已移除标签“{0}”", currentTag!.DisplayName)
                        : fl.StatusText,
                    "success");
                _onInvalidate?.Invoke();
                return normalizedItems.Length;
            }

            // Direct execution only occurs when legacy RequestDeleteEntriesAsync skips confirmation
            // (local non-archive, non-trash, non-remote entries with ConfirmBeforeTrash == false).
            var expectedDirectDelete = !isArchiveView
                && !fl.ConfirmBeforeTrash
                && !fl.IsTrashActive
                && !normalizedItems.Any(e => VirtualPath.IsRemotePath(e.FullPath));
            if (!expectedDirectDelete)
                return 0;

            return FinalizeFileListDeleteResult(
                fl,
                normalizedItems,
                existingLocalPaths,
                isArchiveView: false,
                includesRemote: false,
                taskManager,
                beforeTaskIds);
        }
        finally
        {
            ExitFileListDelete(fl);
        }
    }

    private async Task<int> DeleteSelectedPermanentlyViaFileListAsync(
        FileListViewModel fl,
        FileSystemEntry[] items,
        bool confirm)
    {
        if (!TryEnterFileListDelete(fl))
            return 0;

        try
        {
            if (fl.IsBrowseOnly)
                return 0;

            var normalizedItems = NormalizeTreeEntriesForDelete(fl, items);
            if (normalizedItems.Length == 0 || ShouldBlockCloudDelete(fl, normalizedItems))
                return 0;

            if (fl.IsArchiveView || normalizedItems.Any(entry => !IsUsableLocalDeleteEntry(entry)))
            {
                var rejected = LocalizationText.Get("此项目无法永久删除");
                fl.StatusText = rejected;
                ToastManager.Show(rejected, "error");
                return 0;
            }

            if (confirm)
            {
                var subject = normalizedItems.Length == 1
                    ? LocalizationText.Get("confirm.item_quote", normalizedItems[0].Name)
                    : LocalizationText.Get("confirm.selected_items", normalizedItems.Length);
                var message = LocalizationText.Get("confirm.permanent_delete_message", subject);
                var confirmed = await ConfirmDeletePromptAsync(
                    LocalizationText.Get("ui.358"),
                    message,
                    LocalizationText.Get("ui.358"),
                    LocalizationText.Get("ui.094"),
                    isDanger: true).ConfigureAwait(false);
                if (!confirmed)
                    return 0;
            }

            var existingLocalPaths = CaptureExistingLocalPaths(normalizedItems);
            try
            {
                await fl.PermanentlyDeleteCheckedAsync(normalizedItems).ConfigureAwait(false);
                var deletedCount = existingLocalPaths.Count > 0
                    ? existingLocalPaths.Count(path => !EntryExists(path))
                    : normalizedItems.Length;
                if (deletedCount > 0)
                {
                    ToastManager.Show($"已永久删除 {deletedCount} 项", "success");
                    NotifyAffectedDirectories(normalizedItems, isArchiveView: false, fl.CurrentArchivePath);
                    _onInvalidate?.Invoke();
                }
                return deletedCount;
            }
            catch (OperationCanceledException)
            {
                return existingLocalPaths.Count(path => !EntryExists(path));
            }
            catch (Exception ex)
            {
                fl.StatusText = LocalizationText.Get("永久删除失败: {0}", ex.Message);
                var accessPromptTriggered = false;
                var fallbackDir = Path.GetDirectoryName(normalizedItems[0].FullPath) ?? fl.CurrentPath;
                HandleOperationException(ex, "永久删除失败", fallbackDir, retryAction: null, ref accessPromptTriggered);
                var partialDeleted = existingLocalPaths.Count(path => !EntryExists(path));
                if (partialDeleted > 0)
                {
                    NotifyAffectedDirectories(normalizedItems, isArchiveView: false, fl.CurrentArchivePath);
                    _onInvalidate?.Invoke();
                }
                return partialDeleted;
            }
        }
        finally
        {
            ExitFileListDelete(fl);
        }
    }

    private async Task<int> DeleteSelectedHeadlessAsync(
        FileSystemEntry[] items,
        bool confirm,
        bool permanent)
    {
        var usable = items
            .Where(item => !item.IsVirtual && !string.IsNullOrWhiteSpace(item.FullPath))
            .DistinctBy(item => item.FullPath, StringComparer.Ordinal)
            .ToArray();
        if (usable.Length == 0)
            return 0;

        var includesArchive = usable.Any(entry => ArchivePathHelper.IsArchivePath(entry.FullPath));
        if (includesArchive)
            return 0;

        var includesRemote = usable.Any(entry => VirtualPath.IsRemotePath(entry.FullPath));
        if (permanent && includesRemote)
        {
            ToastManager.Show(LocalizationText.Get("此项目无法永久删除"), "error");
            return 0;
        }

        if (confirm || (!permanent && includesRemote))
        {
            string title;
            string message;
            string confirmLabel;
            if (permanent)
            {
                var subject = usable.Length == 1
                    ? LocalizationText.Get("confirm.item_quote", usable[0].Name)
                    : LocalizationText.Get("confirm.selected_items", usable.Length);
                title = LocalizationText.Get("ui.358");
                message = LocalizationText.Get("confirm.permanent_delete_message", subject);
                confirmLabel = LocalizationText.Get("ui.358");
            }
            else
            {
                title = LocalizationText.Get("ui.374");
                message = BuildDeleteConfirmationMessage(usable.Length, usable[0].Name, includesRemote, includesArchive: false);
                confirmLabel = LocalizationText.Get("ui.006");
            }

            var confirmed = await ConfirmDeletePromptAsync(
                title,
                message,
                confirmLabel,
                LocalizationText.Get("ui.094"),
                isDanger: true).ConfigureAwait(false);
            if (!confirmed)
                return 0;
        }

        var fileService = _services?.GetService<IFileService>();
        var existingLocalPaths = CaptureExistingLocalPaths(usable);
        var fallbackDir = Path.GetDirectoryName(usable[0].FullPath) ?? string.Empty;

        if (permanent)
        {
            var deletedCount = 0;
            var accessPromptTriggered = false;
            try
            {
                if (fileService is CompositeFileService composite)
                {
                    await composite.PermanentlyDeleteBatchAsync(usable.Select(e => e.FullPath).ToArray()).ConfigureAwait(false);
                    deletedCount = usable.Length;
                }
                else
                {
                    foreach (var item in usable)
                    {
                        if (fileService != null)
                            await fileService.DeletePermanentlyAsync(item.FullPath).ConfigureAwait(false);
                        else
                            DeletePathForce(item.FullPath);
                        deletedCount++;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                deletedCount = Math.Max(deletedCount, existingLocalPaths.Count(path => !EntryExists(path)));
            }
            catch (Exception ex)
            {
                deletedCount = Math.Max(deletedCount, existingLocalPaths.Count(path => !EntryExists(path)));
                HandleOperationException(ex, "永久删除失败", fallbackDir, retryAction: null, ref accessPromptTriggered);
            }

            if (deletedCount > 0)
            {
                ToastManager.Show($"已永久删除 {deletedCount} 项", "success");
                NotifyAffectedDirectories(usable, isArchiveView: false, archivePath: null);
                _onInvalidate?.Invoke();
            }
            return deletedCount;
        }

        // Never privately move files into UndoTrashRoot when trash fails or no IFileService exists.
        if (fileService == null)
        {
            ToastManager.Show(LocalizationText.Get("删除失败: {0}", "文件服务未初始化"), "error");
            return 0;
        }

        var taskManager = _services?.GetService<IBackgroundTaskManager>();
        var beforeTaskIds = CaptureTaskIds(taskManager);
        var operations = new FileOperationService(
            fileService,
            _services?.GetService<IDirectoryChangeNotifier>(),
            _services?.GetService<IAiTagService>(),
            _services?.GetService<IFileTagService>(),
            _services?.GetService<IFileOperationHistoryService>(),
            taskManager,
            logger: null);

        var statusError = string.Empty;
        try
        {
            await operations.DeleteToTrashAsync(usable, fallbackDir, msg => statusError = msg).ConfigureAwait(false);
            var deletedCount = ResolveCompletedDeleteCount(
                usable,
                existingLocalPaths,
                isArchiveView: false,
                archivePath: null,
                originId: null,
                hasFailureStatus: false,
                taskManager,
                beforeTaskIds);
            if (deletedCount > 0)
            {
                ToastManager.Show(
                    includesRemote ? $"已删除 {deletedCount} 项" : $"已将 {deletedCount} 项移到废纸篓",
                    "success");
                NotifyAffectedDirectories(usable, isArchiveView: false, archivePath: null);
                _onInvalidate?.Invoke();
            }
            return deletedCount;
        }
        catch (OperationCanceledException)
        {
            return ResolveCompletedDeleteCount(
                usable,
                existingLocalPaths,
                isArchiveView: false,
                archivePath: null,
                originId: null,
                hasFailureStatus: true,
                taskManager,
                beforeTaskIds);
        }
        catch (Exception ex)
        {
            var accessPromptTriggered = false;
            HandleOperationException(
                ex,
                string.IsNullOrWhiteSpace(statusError) ? "删除失败" : statusError,
                fallbackDir,
                retryAction: null,
                ref accessPromptTriggered);
            var partialDeleted = ResolveCompletedDeleteCount(
                usable,
                existingLocalPaths,
                isArchiveView: false,
                archivePath: null,
                originId: null,
                hasFailureStatus: true,
                taskManager,
                beforeTaskIds);
            if (partialDeleted > 0)
            {
                NotifyAffectedDirectories(usable, isArchiveView: false, archivePath: null);
                _onInvalidate?.Invoke();
            }
            return partialDeleted;
        }
    }

    private bool TryEnterFileListDelete(FileListViewModel fl)
    {
        lock (_deleteGate)
            return _activeFileListDeletes.Add(fl);
    }

    private void ExitFileListDelete(FileListViewModel fl)
    {
        lock (_deleteGate)
            _activeFileListDeletes.Remove(fl);
    }

    private Task<bool> ConfirmDeletePromptAsync(
        string title,
        string message,
        string confirmLabel,
        string? cancelLabel,
        bool isDanger)
    {
        if (ConfirmDeleteHookForTests is { } hook)
            return hook(title, message, confirmLabel, cancelLabel, isDanger);

        return AwCoreDialogs.ConfirmAsync(title, message, confirmLabel, cancelLabel, isDanger);
    }

    private static string BuildDeleteConfirmationMessage(
        int itemCount,
        string firstItemName,
        bool includesRemote,
        bool includesArchive)
    {
        var label = itemCount == 1
            ? LocalizationText.Get("confirm.item_quote", firstItemName)
            : LocalizationText.Get("confirm.selected_items", itemCount);
        return includesArchive
            ? LocalizationText.Get("archive.delete_entries_confirm", label)
            : includesRemote
            ? LocalizationText.Get("confirm.trash_remote_message", label)
            : LocalizationText.Get("confirm.trash_message", label);
    }

    private static FileSystemEntry[] NormalizeTreeEntriesForDelete(
        FileListViewModel fl,
        IEnumerable<FileSystemEntry> items)
    {
        var selected = items
            .Where(entry => entry != null && !entry.IsVirtual && !string.IsNullOrWhiteSpace(entry.FullPath))
            .ToArray();
        if (fl.ViewMode != ViewMode.Tree || selected.Length < 2)
            return selected;

        var selectedFolders = selected
            .Where(entry => entry.IsFolder)
            .Select(entry => entry.FullPath.TrimEnd('/') + '/')
            .ToArray();
        if (selectedFolders.Length == 0)
            return selected;

        return selected
            .Where(entry => !selectedFolders.Any(folder =>
                entry.FullPath.StartsWith(folder, StringComparison.Ordinal)))
            .ToArray();
    }

    private static bool ShouldBlockCloudDelete(FileListViewModel fl, IReadOnlyList<FileSystemEntry> entries)
        => fl.CloudDrive.IsSupported && entries.Any(entry => fl.CloudDrive.ShouldBlockAction(entry, CloudFileAction.Delete));

    private static bool IsUsableLocalDeleteEntry(FileSystemEntry entry)
        => !string.IsNullOrWhiteSpace(entry.FullPath)
            && !entry.IsVirtual
            && !VirtualPath.IsRemotePath(entry.FullPath)
            && !ArchivePathHelper.IsArchivePath(entry.FullPath);

    private static bool IsDeleteFailureStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;
        var deleteFailedPrefix = LocalizationText.Get("删除失败: {0}", string.Empty);
        return (!string.IsNullOrEmpty(deleteFailedPrefix) && status.StartsWith(deleteFailedPrefix, StringComparison.Ordinal))
            || status.StartsWith("删除失败:", StringComparison.Ordinal)
            || status.StartsWith("删除未全部完成", StringComparison.Ordinal);
    }

    private static bool IsTagFailureStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
            return false;
        var tagFailedPrefix = LocalizationText.Get("标签操作失败：{0}", string.Empty);
        return (!string.IsNullOrEmpty(tagFailedPrefix) && status.StartsWith(tagFailedPrefix, StringComparison.Ordinal))
            || status.StartsWith("标签操作失败：", StringComparison.Ordinal);
    }

    private static HashSet<string> CaptureTaskIds(IBackgroundTaskManager? taskManager)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (taskManager == null)
            return ids;
        foreach (var task in taskManager.Tasks)
            ids.Add(task.Id);
        return ids;
    }

    private static List<string> CaptureExistingLocalPaths(IReadOnlyList<FileSystemEntry> entries)
    {
        var paths = new List<string>(entries.Count);
        foreach (var entry in entries)
        {
            if (IsUsableLocalDeleteEntry(entry) && EntryExists(entry.FullPath))
                paths.Add(entry.FullPath);
        }
        return paths;
    }

    private int FinalizeFileListDeleteResult(
        FileListViewModel fl,
        IReadOnlyList<FileSystemEntry> normalizedItems,
        IReadOnlyList<string> existingLocalPaths,
        bool isArchiveView,
        bool includesRemote,
        IBackgroundTaskManager? taskManager,
        HashSet<string> beforeTaskIds)
    {
        var hasFailureStatus = IsDeleteFailureStatus(fl.StatusText);
        var deletedCount = ResolveCompletedDeleteCount(
            normalizedItems,
            existingLocalPaths,
            isArchiveView,
            fl.CurrentArchivePath,
            fl.TaskOriginId,
            hasFailureStatus,
            taskManager,
            beforeTaskIds);

        if (hasFailureStatus)
        {
            ToastManager.Show(fl.StatusText, "error");
        }
        else if (deletedCount > 0)
        {
            var toastMessage = isArchiveView || includesRemote || fl.IsTrashActive
                ? $"已删除 {deletedCount} 项"
                : $"已将 {deletedCount} 项移到废纸篓";
            ToastManager.Show(toastMessage, "success");
        }

        if (deletedCount > 0)
        {
            NotifyAffectedDirectories(normalizedItems, isArchiveView, fl.CurrentArchivePath);
            _onInvalidate?.Invoke();
        }

        return deletedCount;
    }

    private static int ResolveCompletedDeleteCount(
        IReadOnlyList<FileSystemEntry> normalizedItems,
        IReadOnlyList<string> existingLocalPaths,
        bool isArchiveView,
        string? archivePath,
        Guid? originId,
        bool hasFailureStatus,
        IBackgroundTaskManager? taskManager,
        HashSet<string> beforeTaskIds)
    {
        var matchedTask = FindNewDeleteTask(
            taskManager,
            beforeTaskIds,
            normalizedItems,
            isArchiveView,
            archivePath,
            originId);

        if (matchedTask != null)
        {
            var completedItems = matchedTask.Items.Count(r => r.State == FileTaskItemState.Completed);
            if (completedItems > 0)
                return completedItems;

            if (matchedTask.State is BackgroundTaskState.Failed or BackgroundTaskState.Cancelled)
                return 0;

            if (matchedTask.State == BackgroundTaskState.Completed)
                return hasFailureStatus ? 0 : normalizedItems.Count;
        }

        if (hasFailureStatus)
        {
            return isArchiveView
                ? 0
                : existingLocalPaths.Count(path => !EntryExists(path));
        }

        return normalizedItems.Count;
    }

    private static BackgroundTaskInfo? FindNewDeleteTask(
        IBackgroundTaskManager? taskManager,
        HashSet<string> beforeTaskIds,
        IReadOnlyList<FileSystemEntry> normalizedItems,
        bool isArchiveView,
        string? archivePath,
        Guid? originId)
    {
        if (taskManager == null)
            return null;

        var targetPaths = new HashSet<string>(
            normalizedItems.Select(entry => entry.FullPath),
            StringComparer.Ordinal);

        var tasks = taskManager.Tasks;
        for (var i = tasks.Count - 1; i >= 0; i--)
        {
            var task = tasks[i];
            if (beforeTaskIds.Contains(task.Id))
                continue;

            if (isArchiveView)
            {
                if (task.Kind == BackgroundTaskKind.Generic
                    && ((originId.HasValue && task.OriginId == originId.Value)
                        || (!string.IsNullOrEmpty(archivePath)
                            && string.Equals(task.Request?.Destination, archivePath, StringComparison.Ordinal))))
                {
                    return task;
                }
                continue;
            }

            if (task.Kind != BackgroundTaskKind.Delete)
                continue;

            if (originId.HasValue && task.OriginId == originId.Value)
                return task;

            if (task.Request?.Sources.Any(source => targetPaths.Contains(source)) == true)
                return task;
        }

        return null;
    }

    private void NotifyAffectedDirectories(
        IReadOnlyList<FileSystemEntry> items,
        bool isArchiveView,
        string? archivePath)
    {
        if (_onDirectoryMutated == null)
            return;

        if (isArchiveView)
        {
            var parent = !string.IsNullOrWhiteSpace(archivePath)
                ? Path.GetDirectoryName(archivePath)
                : null;
            _onDirectoryMutated.Invoke(parent);
            return;
        }

        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (VirtualPath.IsRemotePath(item.FullPath))
                continue;
            var parent = Path.GetDirectoryName(item.FullPath);
            if (!string.IsNullOrWhiteSpace(parent))
                dirs.Add(parent);
        }

        if (dirs.Count == 0)
        {
            _onDirectoryMutated.Invoke(null);
            return;
        }

        foreach (var dir in dirs)
            _onDirectoryMutated.Invoke(dir);
    }

    // ── Rename ──

    public async Task<string?> RenameEntryAsync(FileSystemEntry entry, string newName)
    {
        if (entry == null || entry.IsVirtual || string.IsNullOrWhiteSpace(entry.FullPath))
            return null;

        var trimmed = (newName ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed is "." or ".." || trimmed.Contains('/') || trimmed.Contains('\0'))
        {
            ToastManager.Show("名称无效，请避免包含斜杠或空字符", "error");
            return null;
        }

        if (string.Equals(entry.Name, trimmed, StringComparison.Ordinal))
            return entry.FullPath;

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true })
            return null;

        if (ArchivePathHelper.IsArchivePath(entry.FullPath) || fl?.IsArchiveView == true)
        {
            if (fl == null
                || !fl.IsArchiveView
                || !fl.CanModifyArchive
                || fl.IsDirectoryLoading
                || !ArchivePathHelper.IsArchivePath(entry.FullPath))
            {
                return null;
            }

            var (archivePath, internalPath) = ArchivePathHelper.Parse(entry.FullPath);
            if (!string.Equals(archivePath, fl.CurrentArchivePath, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(internalPath))
            {
                return null;
            }

            var ok = await fl.RenameEntryAsync(entry, trimmed).ConfigureAwait(false);
            if (!ok)
                return null;

            var renamed = fl.SelectedEntries.FirstOrDefault(e =>
                ArchivePathHelper.IsArchivePath(e.FullPath)
                && string.Equals(e.Name, trimmed, StringComparison.Ordinal));
            var renamedPath = renamed?.FullPath;
            _onDirectoryMutated?.Invoke(Path.GetDirectoryName(archivePath));
            if (!string.IsNullOrEmpty(renamedPath))
                _onSelectPath?.Invoke(renamedPath);
            _onInvalidate?.Invoke();
            return renamedPath ?? entry.FullPath;
        }

        if (IsVirtualOrSentinelPath(entry.FullPath))
            return null;

        var parentDir = Path.GetDirectoryName(entry.FullPath);
        if (string.IsNullOrEmpty(parentDir))
        {
            ToastManager.Show("无法确定所在目录", "error");
            return null;
        }

        var isDir = Directory.Exists(entry.FullPath);
        var isFile = !isDir && File.Exists(entry.FullPath);
        if (!isDir && !isFile)
        {
            ToastManager.Show($"项目不存在：{entry.Name}", "error");
            return null;
        }

        var newPath = Path.Combine(parentDir, trimmed);
        var caseOnlyRename = string.Equals(entry.FullPath, newPath, StringComparison.OrdinalIgnoreCase);
        if (!caseOnlyRename && PathExists(newPath))
        {
            ToastManager.Show($"已存在同名项目“{trimmed}”", "error");
            return null;
        }

        try
        {
            var fileService = _services?.GetService<IFileService>();
            var history = _services?.GetService<IFileOperationHistoryService>();
            var recordedByComposite = fileService is CompositeFileService && history != null;

            if (fileService != null)
            {
                await fileService.RenameAsync(entry.FullPath, trimmed).ConfigureAwait(false);
            }
            else if (caseOnlyRename)
            {
                var tmp = Path.Combine(parentDir, $".macexplorer-rename-{Guid.NewGuid():N}");
                MovePath(entry.FullPath, tmp, isDir);
                MovePath(tmp, newPath, isDir);
            }
            else
            {
                MovePath(entry.FullPath, newPath, isDir);
            }

            if (!recordedByComposite)
                PushLocalUndoStep(new UndoRenameStep(entry.FullPath, newPath, CaptureSnapshotSafe(newPath, content: false, CancellationToken.None)));

            var tagService = _services?.GetService<IFileTagService>();
            if (tagService != null)
            {
                try { await tagService.UpdatePathAsync(entry.FullPath, newPath).ConfigureAwait(false); }
                catch { }
            }
            var aiTagService = _services?.GetService<IAiTagService>();
            if (aiTagService != null)
            {
                try { await aiTagService.UpdateFilePathAsync(entry.FullPath, newPath).ConfigureAwait(false); }
                catch { }
            }
            if (isDir)
            {
                var pinnedService = _services?.GetService<IPinnedFolderService>();
                if (pinnedService != null)
                {
                    try { await pinnedService.UpdateFolderPathAsync(entry.FullPath, newPath, trimmed).ConfigureAwait(false); }
                    catch { }
                }
            }

            ToastManager.Show($"已重命名为“{trimmed}”", "success");
            await SafeRefreshAsync(parentDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(newPath);
            _onInvalidate?.Invoke();
            return newPath;
        }
        catch (Exception ex)
        {
            var accessPromptTriggered = false;
            HandleOperationException(
                ex,
                "重命名失败",
                parentDir,
                () => RenameEntryAsync(entry, trimmed),
                ref accessPromptTriggered);
            return null;
        }
    }

    // ── Create Folder / File ──

    public async Task<string?> CreateFolderAsync(
        string targetDir,
        string baseName = "新建文件夹",
        bool triggerInlineRename = true)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ToastManager.Show("无法在当前位置新建文件夹", "error");
            return null;
        }

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true })
            return null;

        if (ArchivePathHelper.IsArchivePath(targetDir) || fl?.IsArchiveView == true)
            return await CreateArchiveItemAsync(fl, targetDir, extension: null, folder: true, triggerInlineRename).ConfigureAwait(false);

        if (IsVirtualOrSentinelPath(targetDir) || !Directory.Exists(targetDir))
        {
            ToastManager.Show("无法在当前位置新建文件夹", "error");
            return null;
        }

        try
        {
            var uniquePath = GetUniquePath(targetDir, string.IsNullOrWhiteSpace(baseName) ? "新建文件夹" : baseName);
            var folderName = Path.GetFileName(uniquePath);

            var fileService = _services?.GetService<IFileService>();
            var history = _services?.GetService<IFileOperationHistoryService>();
            var recordedByComposite = fileService is CompositeFileService && history != null;

            string createdPath;
            if (fileService != null)
            {
                createdPath = await fileService.CreateFolderAsync(targetDir, folderName).ConfigureAwait(false);
            }
            else
            {
                createdPath = NewFileWriter.CreateFolder(targetDir, folderName);
            }

            if (!recordedByComposite)
                PushLocalUndoStep(new UndoCreateStep(createdPath, IsDirectory: true, CaptureSnapshotSafe(createdPath, content: true, CancellationToken.None)));

            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(createdPath);
            if (triggerInlineRename)
                _onPendingRename?.Invoke(createdPath);
            _onInvalidate?.Invoke();
            return createdPath;
        }
        catch (Exception ex)
        {
            var accessPromptTriggered = false;
            HandleOperationException(
                ex,
                "新建文件夹失败",
                targetDir,
                () => CreateFolderAsync(targetDir, baseName, triggerInlineRename),
                ref accessPromptTriggered);
            return null;
        }
    }

    public async Task<string?> CreateFileAsync(
        string targetDir,
        string extension = ".txt",
        string? baseName = null,
        bool triggerInlineRename = true)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            ToastManager.Show("无法在当前位置新建文件", "error");
            return null;
        }

        var normalizedExt = string.IsNullOrWhiteSpace(extension)
            ? ".txt"
            : (extension.StartsWith('.') ? extension : "." + extension);

        var fl = SafeGetActiveList();
        if (fl is { IsBrowseOnly: true })
            return null;

        if (ArchivePathHelper.IsArchivePath(targetDir) || fl?.IsArchiveView == true)
            return await CreateArchiveItemAsync(fl, targetDir, normalizedExt, folder: false, triggerInlineRename).ConfigureAwait(false);

        if (IsVirtualOrSentinelPath(targetDir) || !Directory.Exists(targetDir))
        {
            ToastManager.Show("无法在当前位置新建文件", "error");
            return null;
        }

        var fileName = string.IsNullOrWhiteSpace(baseName)
            ? $"未命名{normalizedExt}"
            : (Path.HasExtension(baseName) ? baseName : baseName + normalizedExt);

        var starter = normalizedExt.ToLowerInvariant() switch
        {
            ".md" => "# 新建文档\n\n",
            ".json" => "{\n  \n}\n",
            _ => string.Empty
        };
        var contentBytes = Encoding.UTF8.GetBytes(starter);

        try
        {
            var preferredPath = Path.Combine(targetDir, fileName);
            var fileService = _services?.GetService<IFileService>();
            var history = _services?.GetService<IFileOperationHistoryService>();
            var recordedByComposite = fileService is CompositeFileService && history != null;

            string createdPath;
            if (fileService != null)
            {
                createdPath = await fileService.CreateFileWithContentAsync(targetDir, fileName, contentBytes).ConfigureAwait(false);
            }
            else
            {
                createdPath = await NewFileWriter.WriteAsync(
                    preferredPath,
                    (stream, token) => stream.WriteAsync(contentBytes, token).AsTask()).ConfigureAwait(false);
            }

            if (!recordedByComposite)
                PushLocalUndoStep(new UndoCreateStep(createdPath, IsDirectory: false, CaptureSnapshotSafe(createdPath, content: true, CancellationToken.None)));

            await SafeRefreshAsync(targetDir).ConfigureAwait(false);
            _onSelectPath?.Invoke(createdPath);
            if (triggerInlineRename)
                _onPendingRename?.Invoke(createdPath);
            _onInvalidate?.Invoke();
            return createdPath;
        }
        catch (Exception ex)
        {
            var accessPromptTriggered = false;
            HandleOperationException(
                ex,
                "新建文件失败",
                targetDir,
                () => CreateFileAsync(targetDir, extension, baseName, triggerInlineRename),
                ref accessPromptTriggered);
            return null;
        }
    }

    private async Task<string?> CreateArchiveItemAsync(
        FileListViewModel? fl,
        string targetDir,
        string? extension,
        bool folder,
        bool triggerInlineRename)
    {
        if (!CanCreateInArchive(fl, targetDir))
        {
            ToastManager.Show(folder ? "无法在当前位置新建文件夹" : "无法在当前位置新建文件", "error");
            return null;
        }

        // Reuse shared legacy NewItemActions / LoadNewItemActionsAsync catalog for writable ZIPs.
        try
        {
            await fl!.LoadNewItemActionsAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            // App availability lookup is best-effort; re-guard and fall back to core VM creation below.
        }

        // Guard against active pane focus change or path navigation while loading actions.
        if (!ReferenceEquals(fl, SafeGetActiveList()) || !CanCreateInArchive(fl, targetDir))
            return null;

        var expectedArchivePath = fl.CurrentArchivePath!;
        var previousEntries = fl.Entries.Select(e => e.FullPath).ToHashSet(StringComparer.Ordinal);
        var previousStatus = fl.StatusText;
        string? renameRequestedPath = null;

        void OnRenameRequested(FileSystemEntry entry)
        {
            if (entry != null
                && !string.IsNullOrWhiteSpace(entry.FullPath)
                && ArchivePathHelper.IsArchivePath(entry.FullPath)
                && string.Equals(ArchivePathHelper.Parse(entry.FullPath).archivePath, expectedArchivePath, StringComparison.Ordinal))
            {
                renameRequestedPath = entry.FullPath;
            }
        }

        fl.RenameRequested += OnRenameRequested;
        try
        {
            var sharedAction = FindSharedNewItemAction(fl, extension, folder);
            if (sharedAction?.Execute != null)
            {
                await sharedAction.Execute().ConfigureAwait(false);
            }
            else if (folder)
            {
                await fl.CreateNewFolderInDirectoryAsync(targetDir).ConfigureAwait(false);
            }
            else
            {
                await fl.CreateNewFileInDirectoryAsync(targetDir, extension).ConfigureAwait(false);
            }
        }
        finally
        {
            fl.RenameRequested -= OnRenameRequested;
        }

        var stillFocusedOnTarget = ReferenceEquals(fl, SafeGetActiveList())
            && fl.IsArchiveView
            && PathsEqual(targetDir, fl.CurrentPath)
            && string.Equals(fl.CurrentArchivePath, expectedArchivePath, StringComparison.Ordinal);

        var createdPath = renameRequestedPath;
        if (string.IsNullOrEmpty(createdPath) && stillFocusedOnTarget)
        {
            createdPath = fl.SelectedEntries
                .Select(e => e.FullPath)
                .FirstOrDefault(p => ArchivePathHelper.IsArchivePath(p) && !previousEntries.Contains(p))
                ?? fl.Entries
                    .Select(e => e.FullPath)
                    .FirstOrDefault(p => ArchivePathHelper.IsArchivePath(p) && !previousEntries.Contains(p));
        }

        if (!string.IsNullOrEmpty(createdPath))
        {
            _onDirectoryMutated?.Invoke(Path.GetDirectoryName(expectedArchivePath));
            if (stillFocusedOnTarget)
            {
                _onSelectPath?.Invoke(createdPath);
                if (triggerInlineRename)
                    _onPendingRename?.Invoke(createdPath);
            }
            _onInvalidate?.Invoke();
            return createdPath;
        }

        if (stillFocusedOnTarget
            && !string.Equals(fl.StatusText, previousStatus, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(fl.StatusText))
        {
            ToastManager.Show(fl.StatusText, "error");
        }

        _onInvalidate?.Invoke();
        return null;
    }

    private static ContextMenuAction? FindSharedNewItemAction(
        FileListViewModel fl,
        string? extension,
        bool folder)
    {
        IReadOnlyList<ContextMenuAction>? actions;
        try
        {
            actions = fl.NewItemActions;
        }
        catch
        {
            return null;
        }

        if (actions == null || actions.Count == 0)
            return null;

        for (var i = 0; i < actions.Count; i++)
        {
            var action = actions[i];
            if (action.IsSeparator || !action.IsEnabled || action.Execute == null)
                continue;

            if (folder)
            {
                if (action.Tag == null && action.ShortcutId == ShortcutIds.NewFolder)
                    return action;
            }
            else if (action.Tag is string tagExt
                && string.Equals(tagExt, extension, StringComparison.OrdinalIgnoreCase))
            {
                return action;
            }
        }

        return null;
    }

    // ── Undo ──

    public async Task<bool> UndoLastAsync()
    {
        await _undoGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var history = _services?.GetService<IFileOperationHistoryService>();
            var historyRecords = history?.Records ?? [];
            var historyTop = historyRecords.LastOrDefault(r => r.HasUndoableItems);
            var localTop = PeekAvailableLocalUndo();

            if (localTop == null && historyTop == null)
            {
                ToastManager.Show("没有可撤销的操作", "info");
                return false;
            }

            var useLocal = localTop != null && ShouldPreferLocalUndo(localTop, historyTop, historyRecords);
            if (!useLocal)
            {
                var ok = await history!.UndoLastAsync().ConfigureAwait(false);
                if (ok)
                {
                    await SafeRefreshAsync().ConfigureAwait(false);
                    ToastManager.Show("已撤销上一步操作", "info");
                    _onInvalidate?.Invoke();
                }
                return ok;
            }

            try
            {
                var outcome = ApplyUndoStep(localTop!.Step);
                switch (outcome)
                {
                    case UndoOutcome.Applied:
                        RemoveLocalUndoEntry(localTop);
                        await SafeRefreshAsync().ConfigureAwait(false);
                        ToastManager.Show("已撤销上一步操作", "info");
                        _onInvalidate?.Invoke();
                        return true;

                    case UndoOutcome.Missing:
                        RemoveLocalUndoEntry(localTop);
                        ToastManager.Show("项目已不存在，无法撤销", "warning");
                        return false;

                    case UndoOutcome.Blocked:
                    default:
                        // Preserve any backup on disk and mark unavailable so continuous undo neither
                        // repeats the failed step nor skips behind it to corrupt overlapping state.
                        localTop.IsUnavailable = true;
                        ToastManager.Show("项目已被修改或位置被占用，无法安全撤销", "warning");
                        return false;
                }
            }
            catch (Exception ex)
            {
                localTop!.IsUnavailable = true;
                var accessPromptTriggered = false;
                HandleOperationException(
                    ex,
                    "撤销失败",
                    SafeGetActiveList()?.CurrentPath,
                    SafeRefreshAsync,
                    ref accessPromptTriggered);
                return false;
            }
        }
        finally
        {
            _undoGate.Release();
        }
    }

    private static bool ShouldPreferLocalUndo(
        UndoStackEntry localTop,
        FileOperationRecord? historyTop,
        IReadOnlyList<FileOperationRecord> historyRecords)
    {
        if (historyTop == null)
            return true;

        if (localTop.HistoryRecordIdAtPush == historyTop.Id)
            return true;

        if (localTop.HistoryRecordIdAtPush == null)
            return false;

        var pushIdx = -1;
        var topIdx = -1;
        for (var i = 0; i < historyRecords.Count; i++)
        {
            if (historyRecords[i].Id == localTop.HistoryRecordIdAtPush) pushIdx = i;
            if (historyRecords[i].Id == historyTop.Id) topIdx = i;
        }

        if (pushIdx >= 0 && topIdx >= 0)
            return pushIdx >= topIdx;

        return localTop.TimestampUtc >= historyTop.Timestamp.ToUniversalTime();
    }

    private bool HasAvailableLocalUndo()
    {
        foreach (var entry in _undoStack)
        {
            if (!entry.IsUnavailable)
                return true;
        }
        return false;
    }

    private UndoStackEntry? PeekAvailableLocalUndo()
    {
        while (_undoStack.Count > 0 && _undoStack.Peek().IsUnavailable)
            _undoStack.Pop();
        return _undoStack.Count > 0 ? _undoStack.Peek() : null;
    }

    private void RemoveLocalUndoEntry(UndoStackEntry entry)
    {
        if (_undoStack.Count > 0 && ReferenceEquals(_undoStack.Peek(), entry))
        {
            _undoStack.Pop();
            return;
        }

        var remaining = _undoStack.Where(e => !ReferenceEquals(e, entry)).Reverse().ToArray();
        _undoStack.Clear();
        foreach (var item in remaining)
            _undoStack.Push(item);
    }

    private static UndoOutcome ApplyUndoStep(UndoStep step)
    {
        switch (step)
        {
            case UndoCreateStep create:
                if (!EntryExists(create.CreatedPath))
                    return UndoOutcome.Missing;
                if (create.Snapshot != null
                    && FileIdentitySnapshot.Capture(create.CreatedPath, content: true) != create.Snapshot)
                    return UndoOutcome.Blocked;
                DeleteEntryRecursiveSafe(create.CreatedPath);
                return UndoOutcome.Applied;

            case UndoRenameStep rename:
                if (!EntryExists(rename.NewPath))
                    return UndoOutcome.Missing;
                if (rename.Snapshot != null
                    && FileIdentitySnapshot.Capture(rename.NewPath, content: false) != rename.Snapshot)
                    return UndoOutcome.Blocked;
                var caseOnly = string.Equals(rename.OldPath, rename.NewPath, StringComparison.OrdinalIgnoreCase);
                if (!caseOnly && EntryExists(rename.OldPath))
                    return UndoOutcome.Blocked;
                if (caseOnly)
                {
                    var parent = Path.GetDirectoryName(rename.NewPath)!;
                    var tmp = Path.Combine(parent, $".macexplorer-undo-rename-{Guid.NewGuid():N}");
                    CompositeFileService.MoveOwnedPath(rename.NewPath, tmp);
                    CompositeFileService.MoveOwnedPath(tmp, rename.OldPath);
                }
                else
                {
                    CompositeFileService.MoveOwnedPath(rename.NewPath, rename.OldPath);
                }
                return UndoOutcome.Applied;

            case UndoMoveStep move:
                if (!EntryExists(move.NewPath))
                    return UndoOutcome.Missing;
                if (move.Snapshot != null
                    && FileIdentitySnapshot.Capture(move.NewPath, content: false) != move.Snapshot)
                    return UndoOutcome.Blocked;
                if (EntryExists(move.OldPath))
                    return UndoOutcome.Blocked;
                EnsureParentDirectory(move.OldPath);
                CompositeFileService.MoveOwnedPath(move.NewPath, move.OldPath);
                return UndoOutcome.Applied;

            case UndoReplaceStep replace:
            {
                if (!EntryExists(replace.TargetPath) || !EntryExists(replace.BackupPath))
                    return UndoOutcome.Blocked;
                if (replace.TargetSnapshot != null
                    && FileIdentitySnapshot.Capture(replace.TargetPath, content: true) != replace.TargetSnapshot)
                    return UndoOutcome.Blocked;
                if (replace.BackupSnapshot != null
                    && FileIdentitySnapshot.Capture(replace.BackupPath, content: true) != replace.BackupSnapshot)
                    return UndoOutcome.Blocked;

                if (replace.IsMove && !string.IsNullOrEmpty(replace.SourcePath))
                {
                    if (EntryExists(replace.SourcePath))
                        return UndoOutcome.Blocked;
                    EnsureParentDirectory(replace.SourcePath);
                    CompositeFileService.MoveOwnedPath(replace.TargetPath, replace.SourcePath);
                    try
                    {
                        CompositeFileService.MoveOwnedPath(replace.BackupPath, replace.TargetPath);
                    }
                    catch
                    {
                        if (!EntryExists(replace.TargetPath) && EntryExists(replace.SourcePath))
                            CompositeFileService.MoveOwnedPath(replace.SourcePath, replace.TargetPath);
                        throw;
                    }
                }
                else
                {
                    var discarded = Path.Combine(replace.BackupRoot, "replaced-output");
                    CompositeFileService.MoveOwnedPath(replace.TargetPath, discarded);
                    try
                    {
                        CompositeFileService.MoveOwnedPath(replace.BackupPath, replace.TargetPath);
                    }
                    catch
                    {
                        if (!EntryExists(replace.TargetPath) && EntryExists(discarded))
                            CompositeFileService.MoveOwnedPath(discarded, replace.TargetPath);
                        throw;
                    }
                }

                TryDeleteTempDirectory(replace.BackupRoot);
                return UndoOutcome.Applied;
            }

            case UndoRemoveEmptyDirectoryStep removedDir:
                if (File.Exists(removedDir.DirectoryPath) && TryGetLinkTarget(removedDir.DirectoryPath) == null)
                    return UndoOutcome.Blocked;
                Directory.CreateDirectory(removedDir.DirectoryPath);
                return UndoOutcome.Applied;

            case UndoDeleteBackupStep del:
                if (!EntryExists(del.BackupPath))
                    return UndoOutcome.Missing;
                EnsureParentDirectory(del.OriginalPath);
                var restoreTarget = EntryExists(del.OriginalPath)
                    ? GetUniquePath(Path.GetDirectoryName(del.OriginalPath)!, Path.GetFileName(del.OriginalPath))
                    : del.OriginalPath;
                CompositeFileService.MoveOwnedPath(del.BackupPath, restoreTarget);
                TryCleanupEmptyUndoTrashParent(del.BackupPath);
                return UndoOutcome.Applied;

            case UndoBatchStep batch:
            {
                var anyApplied = false;
                var anyBlocked = false;
                for (var i = batch.Steps.Count - 1; i >= 0; i--)
                {
                    var sub = ApplyUndoStep(batch.Steps[i]);
                    if (sub == UndoOutcome.Applied) anyApplied = true;
                    else if (sub == UndoOutcome.Blocked) anyBlocked = true;
                }
                if (anyBlocked && !anyApplied) return UndoOutcome.Blocked;
                return anyApplied ? UndoOutcome.Applied : UndoOutcome.Missing;
            }

            default:
                return UndoOutcome.Missing;
        }
    }

    private void PushLocalUndoStep(UndoStep step)
    {
        var lastHistoryId = _services?.GetService<IFileOperationHistoryService>()?.Records.LastOrDefault()?.Id;
        _undoStack.Push(new UndoStackEntry(DateTime.UtcNow, lastHistoryId, step));
    }

    private void PushLocalUndoSteps(List<UndoStep> steps)
    {
        if (steps.Count == 1)
            PushLocalUndoStep(steps[0]);
        else if (steps.Count > 1)
            PushLocalUndoStep(new UndoBatchStep(steps.ToArray()));
    }

    // ── Clipboard & Cancellation Helpers ──

    private void ClearInternalClipboard()
    {
        _internalClipboardPaths.Clear();
        _internalClipboardIsCut = false;
        _usingInternalClipboardFallback = false;
    }

    private void SetInternalClipboard(string[] paths, bool isCut)
    {
        var safePaths = paths
            .Where(p => !IsVirtualOrSentinelPath(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        _internalClipboardPaths.Clear();
        if (safePaths.Length == 0)
        {
            _internalClipboardIsCut = false;
            _usingInternalClipboardFallback = false;
            return;
        }

        _internalClipboardPaths.AddRange(safePaths);
        _internalClipboardIsCut = isCut;
        _usingInternalClipboardFallback = true;
    }

    private void ConsumeInternalMovedSources(HashSet<string> movedSources, FileListViewModel? fl)
    {
        _internalClipboardPaths.RemoveAll(p => movedSources.Contains(p));
        if (_internalClipboardPaths.Count == 0)
        {
            _internalClipboardIsCut = false;
            _usingInternalClipboardFallback = false;
        }
        if (fl != null)
            fl.CutPaths.ExceptWith(movedSources);
    }

    private void ConsumeMovedSourcesAfterLocalPaste(
        HashSet<string> completedMoveSources,
        IClipboardService? clipboard,
        ClipboardEntry? clipboardEntry,
        FileListViewModel? fl)
    {
        if (_usingInternalClipboardFallback)
        {
            _internalClipboardPaths.RemoveAll(p =>
                completedMoveSources.Contains(p)
                || completedMoveSources.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))));
            if (_internalClipboardPaths.Count == 0)
            {
                _internalClipboardIsCut = false;
                _usingInternalClipboardFallback = false;
            }
        }

        if (clipboardEntry != null)
        {
            clipboardEntry.SourcePaths.RemoveAll(p =>
                completedMoveSources.Contains(p)
                || (!string.IsNullOrWhiteSpace(p) && completedMoveSources.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))));
            if (clipboardEntry.IsEmpty && clipboard != null && ReferenceEquals(SafeGetClipboardEntry(clipboard), clipboardEntry))
            {
                try { clipboard.Clear(); } catch { }
            }
        }

        if (fl != null)
        {
            fl.CutPaths.RemoveWhere(p =>
                completedMoveSources.Contains(p)
                || (!string.IsNullOrWhiteSpace(p) && completedMoveSources.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)))));
        }
    }

    private (List<string> Paths, bool IsMove, FileTag? SourceTag, ClipboardEntry? Entry) ResolveClipboardPathsForDirectUse(
        IClipboardService? clipboard)
    {
        static List<string> FilterSafePaths(IEnumerable<string> raw)
            => raw.Where(p => !IsVirtualOrSentinelPath(p)).ToList();

        if (!_usingInternalClipboardFallback && clipboard != null)
        {
            var kind = SafeGetPasteKind(clipboard);
            if (kind == ClipboardPasteKind.ExternalFiles)
            {
                if (!TryAdoptExternalFilesSafe(clipboard))
                    return ([], false, null, null);
            }

            var entry = SafeGetClipboardEntry(clipboard);
            if (entry is { IsEmpty: false })
            {
                var safe = FilterSafePaths(entry.SourcePaths);
                return safe.Count > 0
                    ? (safe, entry.Operation == ClipboardOperation.Cut, entry.SourceTag, entry)
                    : ([], false, null, null);
            }

            return ([], false, null, null);
        }

        if (_internalClipboardPaths.Count > 0)
        {
            var safe = FilterSafePaths(_internalClipboardPaths);
            return safe.Count > 0 ? (safe, _internalClipboardIsCut, null, null) : ([], false, null, null);
        }

        if (clipboard != null)
        {
            var kind = SafeGetPasteKind(clipboard);
            if (kind == ClipboardPasteKind.ExternalFiles && !TryAdoptExternalFilesSafe(clipboard))
                return ([], false, null, null);

            var entry = SafeGetClipboardEntry(clipboard);
            if (entry is { IsEmpty: false })
            {
                var safe = FilterSafePaths(entry.SourcePaths);
                return safe.Count > 0
                    ? (safe, entry.Operation == ClipboardOperation.Cut, entry.SourceTag, entry)
                    : ([], false, null, null);
            }
        }

        return ([], false, null, null);
    }

    private static ClipboardPasteKind SafeGetPasteKind(IClipboardService clipboard)
    {
        try { return clipboard.GetPasteKind(); }
        catch { return ClipboardPasteKind.None; }
    }

    private static bool TryAdoptExternalFilesSafe(IClipboardService clipboard)
    {
        try { return clipboard.TryAdoptExternalFiles(); }
        catch { return false; }
    }

    private static ClipboardEntry? SafeGetClipboardEntry(IClipboardService clipboard)
    {
        try { return clipboard.GetClipboardEntry(); }
        catch { return null; }
    }

    private sealed class TaskCancellationBridge : IDisposable
    {
        private readonly IBackgroundTaskManager? _taskManager;
        private readonly Action? _onTasksChanged;
        private CancellationTokenRegistration _registration;

        public TaskCancellationBridge(
            IBackgroundTaskManager? taskManager,
            Guid originId,
            CancellationToken ct)
        {
            if (taskManager == null || !ct.CanBeCanceled)
                return;

            _taskManager = taskManager;
            var existingIds = taskManager.Tasks.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);

            void CancelMatching()
            {
                foreach (var task in taskManager.Tasks)
                {
                    if (!task.IsActive || existingIds.Contains(task.Id))
                        continue;
                    if (task.OriginId == originId || task.Kind is BackgroundTaskKind.Copy or BackgroundTaskKind.Move)
                        taskManager.CancelTask(task.Id);
                }
            }

            _onTasksChanged = () =>
            {
                if (ct.IsCancellationRequested)
                    CancelMatching();
            };

            taskManager.TasksChanged += _onTasksChanged;
            _registration = ct.Register(CancelMatching);
        }

        public void Dispose()
        {
            _registration.Dispose();
            if (_taskManager != null && _onTasksChanged != null)
                _taskManager.TasksChanged -= _onTasksChanged;
        }
    }

    private static IDisposable BindCancellationToTaskManager(
        IBackgroundTaskManager? taskManager,
        Guid originId,
        CancellationToken ct)
        => new TaskCancellationBridge(taskManager, originId, ct);

    private FileListViewModel? SafeGetActiveList()
    {
        try { return _getActiveList(); }
        catch { return null; }
    }

    // ── Preflight / Verification / Safe IO Helpers ──

    private static InventoryNode ScanInventoryNode(
        string fullPath,
        string? expectedDest,
        Dictionary<string, TargetSnapshot?> originals,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var attrs = File.GetAttributes(fullPath);
        var isDir = (attrs & FileAttributes.Directory) != 0;
        FileSystemInfo info = isDir ? new DirectoryInfo(fullPath) : new FileInfo(fullPath);
        var linkTarget = info.LinkTarget;
        var isSymlink = linkTarget != null;
        var size = !isDir && !isSymlink && info is FileInfo fi ? fi.Length : 0;
        var identity = CaptureSnapshotSafe(fullPath, content: false, ct);

        var node = new InventoryNode(
            fullPath,
            Path.GetFileName(fullPath),
            isDir,
            isSymlink,
            linkTarget,
            size,
            info.LastWriteTimeUtc,
            info.CreationTimeUtc,
            identity);

        TargetSnapshot? existingDest = null;
        if (expectedDest != null)
        {
            if (!originals.TryGetValue(expectedDest, out existingDest))
            {
                existingDest = CaptureTargetSnapshot(expectedDest, ct);
                originals[expectedDest] = existingDest;
            }
        }

        if (isDir && !isSymlink)
        {
            var canRecurseDest = existingDest is { IsDirectory: true, IsSymbolicLink: false };
            foreach (var childPath in Directory.EnumerateFileSystemEntries(fullPath).OrderBy(p => p, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var childDest = canRecurseDest
                    ? Path.Combine(expectedDest!, Path.GetFileName(childPath))
                    : null;
                node.Children.Add(ScanInventoryNode(childPath, childDest, originals, ct));
            }
        }

        return node;
    }

    private static void ReserveProjectedTree(
        InventoryNode node,
        string targetPath,
        Dictionary<string, InventoryNode> projected)
    {
        projected[targetPath] = node;
        if (node.IsDirectory && !node.IsSymbolicLink)
        {
            foreach (var child in node.Children)
                ReserveProjectedTree(child, Path.Combine(targetPath, child.Name), projected);
        }
    }

    private static void VerifyPlanBeforeExecution(IReadOnlyList<PlannedNode> plannedRoots, CancellationToken ct)
    {
        void Verify(PlannedNode plan)
        {
            ct.ThrowIfCancellationRequested();
            if (plan.Action is PlannedActionKind.Skip or PlannedActionKind.NoOp)
                return;

            VerifySourceMatchesNode(plan.Source, ct);
            if (!plan.FromBatch)
            {
                var currentTarget = CaptureTargetSnapshot(plan.TargetPath, ct);
                if (!SnapshotsMatch(plan.ExpectedTarget, currentTarget))
                    throw new IOException($"目标位置已发生变化：{plan.TargetPath}");
            }

            if (plan.Action == PlannedActionKind.MergeDirectory)
            {
                foreach (var child in plan.Children)
                    Verify(child);
            }
        }

        foreach (var root in plannedRoots)
            Verify(root);
    }

    private static void VerifySourceMatchesNode(InventoryNode node, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = CaptureTargetSnapshot(node.FullPath, ct)
            ?? throw new FileNotFoundException($"源项目已不存在：{node.FullPath}", node.FullPath);

        if (current.IsDirectory != node.IsDirectory
            || current.IsSymbolicLink != node.IsSymbolicLink
            || current.Identity != node.Identity
            || (!node.IsDirectory && !node.IsSymbolicLink
                && (current.Size != node.Size || current.LastModifiedUtc != node.LastModifiedUtc)))
        {
            throw new IOException($"源项目已发生变化：{node.FullPath}");
        }
    }

    private static void VerifyCopiedTreeMatchesSource(InventoryNode node, string copiedPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var currentSource = CaptureTargetSnapshot(node.FullPath, ct)
            ?? throw new FileNotFoundException(node.FullPath);
        var currentDest = CaptureTargetSnapshot(copiedPath, ct)
            ?? throw new IOException($"复制校验失败：{copiedPath}");

        if (currentSource.IsSymbolicLink != currentDest.IsSymbolicLink
            || (!currentSource.IsSymbolicLink && currentSource.IsDirectory != currentDest.IsDirectory))
            throw new IOException($"复制校验失败：{node.FullPath}");

        if (currentSource.IsSymbolicLink)
        {
            if (TryGetLinkTarget(node.FullPath) != TryGetLinkTarget(copiedPath))
                throw new IOException($"符号链接校验失败：{node.FullPath}");
            return;
        }

        if (currentSource.IsDirectory)
        {
            var liveChildren = Directory.EnumerateFileSystemEntries(node.FullPath)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToArray();
            if (liveChildren.Length != node.Children.Count)
                throw new IOException($"源目录内容已变化：{node.FullPath}");

            for (var i = 0; i < node.Children.Count; i++)
            {
                if (!string.Equals(liveChildren[i], node.Children[i].FullPath, StringComparison.Ordinal))
                    throw new IOException($"源目录内容已变化：{node.FullPath}");
                VerifyCopiedTreeMatchesSource(node.Children[i], Path.Combine(copiedPath, node.Children[i].Name), ct);
            }
            return;
        }

        if (currentSource.Size != currentDest.Size || currentSource.Size != node.Size)
            throw new IOException($"文件大小已变化：{node.FullPath}");

        VerifyFileBytesEqual(node.FullPath, copiedPath, currentSource.Size, ct);
        var recheckSource = CaptureTargetSnapshot(node.FullPath, ct);
        var recheckDest = CaptureTargetSnapshot(copiedPath, ct);
        if (!SnapshotsMatch(currentSource, recheckSource) || !SnapshotsMatch(currentDest, recheckDest))
            throw new IOException($"文件在校验期间发生变化：{node.FullPath}");
    }

    private static void VerifySourceTreeStillMatchesDestination(InventoryNode node, string destPath, CancellationToken ct)
    {
        VerifySourceMatchesNode(node, ct);
        VerifyCopiedTreeMatchesSource(node, destPath, ct);
    }

    private void DeleteVerifiedSourceTreeBottomUp(
        InventoryNode node,
        string destPath,
        ref bool deletedAnySource,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var currentSource = CaptureTargetSnapshot(node.FullPath, ct)
            ?? throw new FileNotFoundException(node.FullPath);

        if (currentSource.Identity != node.Identity
            || currentSource.IsDirectory != node.IsDirectory
            || currentSource.IsSymbolicLink != node.IsSymbolicLink
            || (!node.IsDirectory && !node.IsSymbolicLink
                && (currentSource.Size != node.Size || currentSource.LastModifiedUtc != node.LastModifiedUtc)))
        {
            throw new IOException($"源项目已发生变化：{node.FullPath}");
        }

        if (node.IsDirectory && !node.IsSymbolicLink)
        {
            if (!Directory.Exists(destPath) || TryGetLinkTarget(destPath) != null)
                throw new IOException($"目标目录状态异常：{destPath}");

            foreach (var child in node.Children)
                DeleteVerifiedSourceTreeBottomUp(child, Path.Combine(destPath, child.Name), ref deletedAnySource, ct);
        }

        BeforeDeleteSourceEntryHookForTests?.Invoke(node.FullPath);

        if (!node.IsDirectory || node.IsSymbolicLink)
        {
            // Re-verify bytes immediately before removing each file even after directory-wide verification.
            VerifyCopiedTreeMatchesSource(node, destPath, ct);
        }
        else
        {
            var currentDir = CaptureTargetSnapshot(node.FullPath, ct);
            if (currentDir?.Identity != node.Identity || !Directory.Exists(destPath) || TryGetLinkTarget(destPath) != null)
                throw new IOException($"源目录已发生变化：{node.FullPath}");
        }

        LocalFileMove.DeleteEntry(node.FullPath, node.IsDirectory, node.IsSymbolicLink);
        deletedAnySource = true;
    }

    private static void VerifyFileBytesEqual(string leftPath, string rightPath, long expectedSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var left = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var right = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (left.Length != expectedSize || right.Length != expectedSize)
            throw new IOException($"文件长度不匹配：{leftPath}");
        LocalFileMove.VerifyContentsAsync(left, right, expectedSize).GetAwaiter().GetResult();
    }

    private static void CopyNodeRecursive(InventoryNode node, string destinationPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureParentDirectory(destinationPath);

        if (node.IsSymbolicLink && node.LinkTarget != null)
        {
            if (node.IsDirectory)
                Directory.CreateSymbolicLink(destinationPath, node.LinkTarget);
            else
                File.CreateSymbolicLink(destinationPath, node.LinkTarget);
            return;
        }

        if (node.IsDirectory)
        {
            Directory.CreateDirectory(destinationPath);
            foreach (var child in node.Children)
                CopyNodeRecursive(child, Path.Combine(destinationPath, child.Name), ct);
            try { Directory.SetLastWriteTimeUtc(destinationPath, node.LastModifiedUtc); }
            catch { }
            return;
        }

        CopyFileChunked(node.FullPath, destinationPath, node.LastModifiedUtc, ct);
    }

    private static void CopyFileChunked(string sourceFile, string destinationFile, DateTime lastModifiedUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const int bufferSize = 256 * 1024;
        var buffer = new byte[bufferSize];
        using (var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize))
        using (var output = new FileStream(destinationFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize))
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = input.Read(buffer, 0, buffer.Length);
                if (read == 0) break;
                ct.ThrowIfCancellationRequested();
                output.Write(buffer, 0, read);
            }
            output.Flush();
        }

        try { File.SetLastWriteTimeUtc(destinationFile, lastModifiedUtc); }
        catch { }
    }

    private static bool TrySameVolumeExclusiveMove(string source, string destination, bool isDirectory)
    {
        try
        {
            return NewFileWriter.TryPublish(source, destination, isDirectory);
        }
        catch (IOException ex) when (IsCrossVolumeOrUnsupportedRename(ex))
        {
            return false;
        }
    }

    private static bool TryPublishExclusive(string stagedPath, string destination, bool isDirectory)
    {
        try
        {
            return NewFileWriter.TryPublish(stagedPath, destination, isDirectory);
        }
        catch (IOException ex) when (IsCrossVolumeOrUnsupportedRename(ex))
        {
            if (EntryExists(destination))
                return false;
            CompositeFileService.MoveOwnedPath(stagedPath, destination);
            return true;
        }
    }

    private static bool IsCrossVolumeOrUnsupportedRename(IOException ex)
    {
        if (ex.InnerException is System.ComponentModel.Win32Exception win32)
        {
            // macOS/POSIX: EXDEV (18), ENOTSUP (45), ENOSYS (78), EOPNOTSUPP (102)
            // Windows: ERROR_NOT_SAME_DEVICE (17)
            return OperatingSystem.IsWindows()
                ? win32.NativeErrorCode == 17
                : win32.NativeErrorCode is 18 or 45 or 78 or 102;
        }
        return false;
    }

    private static TargetSnapshot? CaptureTargetSnapshot(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!EntryExists(path))
            return null;

        try
        {
            var attrs = File.GetAttributes(path);
            var isDir = (attrs & FileAttributes.Directory) != 0;
            FileSystemInfo info = isDir ? new DirectoryInfo(path) : new FileInfo(path);
            var isSymlink = info.LinkTarget != null;
            var size = !isDir && !isSymlink && info is FileInfo fi ? fi.Length : 0;
            var identity = CaptureSnapshotSafe(path, content: false, ct);
            return new TargetSnapshot(path, isDir, isSymlink, size, info.LastWriteTimeUtc, info.CreationTimeUtc, identity);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private static bool SnapshotsMatch(TargetSnapshot? expected, TargetSnapshot? actual)
    {
        if (expected == null && actual == null) return true;
        if (expected == null || actual == null) return false;
        return expected.Identity == actual.Identity
            && expected.IsDirectory == actual.IsDirectory
            && expected.IsSymbolicLink == actual.IsSymbolicLink
            && expected.Size == actual.Size
            && expected.LastModifiedUtc == actual.LastModifiedUtc;
    }

    private static FileIdentitySnapshot? CaptureSnapshotSafe(string path, bool content, CancellationToken ct)
    {
        try { return FileIdentitySnapshot.Capture(path, content, ct); }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static bool IsSameLocalEntrySafe(string source, string target, IEqualityComparer<string> comparer)
    {
        if (comparer.Equals(Path.GetFullPath(source), Path.GetFullPath(target)))
            return true;
        try { return CompositeFileService.IsSameLocalEntry(source, target); }
        catch { return false; }
    }

    private static void DeleteEntryRecursiveSafe(string path)
    {
        if (!EntryExists(path)) return;
        var linkTarget = TryGetLinkTarget(path);
        if (linkTarget != null)
        {
            LocalFileMove.DeleteEntry(path, Directory.Exists(path), link: true);
            return;
        }
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    private static void TryDeleteTempDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch
        {
        }
    }

    // ── Error Handling & Permission Prompts ──

    private static void HandleOperationException(
        Exception ex,
        string prefix,
        string? fallbackDir,
        Func<Task>? retryAction,
        ref bool accessPromptTriggered)
    {
        if (DirectoryPermissionCoordinator.IsAccessDenied(ex))
        {
            var deniedPath = DirectoryPermissionCoordinator.ExtractDeniedPath(ex, ex.Message) ?? fallbackDir;
            var deniedDir = ResolvePromptDirectory(deniedPath);
            ToastManager.Show(DirectoryPermissionCoordinator.FormatAccessError(ex, deniedDir ?? deniedPath), "error");
            if (!accessPromptTriggered && !string.IsNullOrWhiteSpace(deniedDir) && retryAction != null)
            {
                accessPromptTriggered = true;
                _ = DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(deniedDir, retryAction, prefix);
            }
            return;
        }

        ToastManager.Show($"{prefix}：{DirectoryPermissionCoordinator.SanitizeStatusText(ex.Message, fallbackDir)}", "error");
    }

    private static string? ResolvePromptDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            if (Directory.Exists(path)) return path;
            if (File.Exists(path)) return Path.GetDirectoryName(path);
            var parent = Path.GetDirectoryName(path);
            return !string.IsNullOrEmpty(parent) && Directory.Exists(parent) ? parent : path;
        }
        catch
        {
            return path;
        }
    }

    // ── Path & IO Helpers ──

    private Task SafeRefreshAsync() => SafeRefreshAsync(null);

    private async Task SafeRefreshAsync(string? affectedDir)
    {
        try
        {
            _onDirectoryMutated?.Invoke(affectedDir);
            var fl = SafeGetActiveList();
            if (fl != null)
            {
                if (!string.IsNullOrWhiteSpace(affectedDir) && fl.ViewMode == ViewMode.Column)
                    await fl.RefreshDirectoryOrColumnAsync(affectedDir).ConfigureAwait(false);
                else
                    await fl.RefreshAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            // Swallow refresh exceptions in headless contexts with no active directory
        }
    }

    private static bool IsVirtualOrSentinelPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;

        return ArchivePathHelper.IsArchivePath(path)
            || TagPathHelper.IsTagPath(path)
            || AiPathHelper.IsAiPath(path)
            || VirtualPath.IsPluginPath(path)
            || VirtualPath.IsHomePath(path)
            || string.Equals(path, VirtualPath.Network, StringComparison.Ordinal)
            || string.Equals(path, VirtualPath.Disks, StringComparison.Ordinal)
            || string.Equals(path, VirtualPath.Git, StringComparison.Ordinal)
            || string.Equals(path, VirtualPath.Settings, StringComparison.Ordinal)
            || string.Equals(path, VirtualPath.SystemTrash, StringComparison.Ordinal);
    }

    private static string[] ExtractValidPaths(IReadOnlyList<FileSystemEntry>? items)
    {
        if (items == null || items.Count == 0)
            return [];

        return items
            .Where(i => i != null && !i.IsVirtual && !IsVirtualOrSentinelPath(i.FullPath))
            .Select(i => i.FullPath)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool PathExists(string path)
        => File.Exists(path) || Directory.Exists(path);

    private static bool EntryExists(string path)
        => File.Exists(path) || Directory.Exists(path) || TryGetLinkTarget(path) != null;

    private static string? TryGetLinkTarget(string path)
    {
        try { return new FileInfo(path).LinkTarget; }
        catch { return null; }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        if (VirtualPath.IsRemotePath(left) || VirtualPath.IsRemotePath(right)
            || TagPathHelper.IsTagPath(left) || TagPathHelper.IsTagPath(right)
            || ArchivePathHelper.IsArchivePath(left) || ArchivePathHelper.IsArchivePath(right))
        {
            return string.Equals(left.TrimEnd('/'), right.TrimEnd('/'), StringComparison.Ordinal);
        }

        try
        {
            var a = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
            return string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.Ordinal);
        }
    }

    private static bool IsSameOrSubdirectory(string sourceDir, string targetDir)
    {
        var s = sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var t = targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(s, t, StringComparison.Ordinal)) return true;
        if (t.StartsWith(s + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return true;

        var realSource = BackgroundTaskManager.Normalize(s);
        var realTarget = BackgroundTaskManager.Normalize(t);
        return BackgroundTaskManager.IsSameOrChildPath(realTarget, realSource);
    }

    private static string BuildDuplicatePath(string sourcePath, Dictionary<string, InventoryNode>? projected = null)
    {
        var dir = Path.GetDirectoryName(sourcePath) ?? string.Empty;
        var isDir = Directory.Exists(sourcePath);
        var name = Path.GetFileName(sourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var stem = isDir ? name : Path.GetFileNameWithoutExtension(name);
        var ext = isDir ? string.Empty : Path.GetExtension(name);

        var candidate = Path.Combine(dir, $"{stem} 副本{ext}");
        if (!EntryExists(candidate) && (projected == null || !projected.ContainsKey(candidate)))
            return candidate;

        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(dir, $"{stem} 副本 {i}{ext}");
            if (!EntryExists(candidate) && (projected == null || !projected.ContainsKey(candidate)))
                return candidate;
        }
    }

    private static string GetUniquePath(string directory, string name, Dictionary<string, InventoryNode>? projected = null)
    {
        var candidate = Path.Combine(directory, name);
        if (!EntryExists(candidate) && (projected == null || !projected.ContainsKey(candidate)))
            return candidate;

        var ext = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        for (var i = 2; ; i++)
        {
            candidate = Path.Combine(directory, $"{stem} {i}{ext}");
            if (!EntryExists(candidate) && (projected == null || !projected.ContainsKey(candidate)))
                return candidate;
        }
    }

    private static void CopyPath(string source, string destination, bool isDirectory)
    {
        EnsureParentDirectory(destination);
        if (isDirectory)
            CopyDirectoryRecursive(source, destination);
        else
            File.Copy(source, destination, overwrite: true);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
            File.Copy(file, destFile, overwrite: true);
        }
        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            var destSubDir = Path.Combine(destinationDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, destSubDir);
        }
    }

    private static void MovePath(string source, string destination, bool isDirectory)
    {
        EnsureParentDirectory(destination);
        if (isDirectory)
            Directory.Move(source, destination);
        else
            File.Move(source, destination);
    }

    private static void DeletePathForce(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
        else if (File.Exists(path))
            File.Delete(path);
    }

    private static void EnsureParentDirectory(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
            Directory.CreateDirectory(parent);
    }

    private static void TryCleanupEmptyUndoTrashParent(string backupPath)
    {
        try
        {
            var parent = Path.GetDirectoryName(backupPath);
            if (!string.IsNullOrEmpty(parent)
                && parent.StartsWith(UndoTrashRoot, StringComparison.Ordinal)
                && Directory.Exists(parent)
                && !Directory.EnumerateFileSystemEntries(parent).Any())
            {
                Directory.Delete(parent, recursive: false);
            }
        }
        catch { }
    }

    private static FileSystemEntry CreateEntryFromNode(InventoryNode node, string fullPath)
    {
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var ext = node.IsDirectory ? string.Empty : Path.GetExtension(name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = node.IsDirectory,
            IsSymbolicLink = node.IsSymbolicLink,
            Size = node.Size,
            LastModified = node.LastModifiedUtc.ToLocalTime(),
            Created = node.CreatedUtc.ToLocalTime(),
            Extension = ext,
            IconKey = node.IsDirectory ? "folder" : FileIconResolver.ResolveIconKey(ext, name)
        };
    }

    private static FileSystemEntry CreateEntryFromSnapshot(TargetSnapshot snapshot)
    {
        var name = Path.GetFileName(snapshot.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var ext = snapshot.IsDirectory ? string.Empty : Path.GetExtension(name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = snapshot.FullPath,
            IsDirectory = snapshot.IsDirectory,
            IsSymbolicLink = snapshot.IsSymbolicLink,
            Size = snapshot.Size,
            LastModified = snapshot.LastModifiedUtc.ToLocalTime(),
            Created = snapshot.CreatedUtc.ToLocalTime(),
            Extension = ext,
            IconKey = snapshot.IsDirectory ? "folder" : FileIconResolver.ResolveIconKey(ext, name)
        };
    }
}
