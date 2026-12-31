using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Platform-agnostic bridge to Win32 clipboard operations and AwAUI text clipboard fallback,
/// allowing full Windows clipboard behavior to be compiled and unit-tested cross-platform.
/// </summary>
public interface IWindowsClipboardBackend
{
    uint GetSequenceNumber();
    bool HasFiles();
    bool HasImage();
    bool TryWriteFiles(IReadOnlyList<string> paths, bool isCut);
    bool TryWriteText(string text);
    Task<bool> TryWriteTextFallbackAsync(string text);
    bool TryWritePngImage(byte[] pngBytes);
    bool TryReadFiles(out string[] paths, out bool isCut);
    byte[]? TryReadImageAsPng();
    bool NeedsUiDispatch => false;
    Task<T> InvokeOnUiThreadAsync<T>(Func<Task<T>> action) => action();
}

/// <summary>
/// AwAUI Windows clipboard service matching the Avalonia WindowsClipboardService behavior:
/// bidirectional CF_HDROP + Preferred DropEffect (Copy/Cut), PNG/CF_DIB image clipboard,
/// delayed async file copy, GetClipboardSequenceNumber change tracking, conflict-safe pasting,
/// cut-source preservation on failure, and directory change notifications.
/// </summary>
public sealed class AwWindowsClipboardService : IClipboardService
{
    private readonly IFileService _fileService;
    private readonly IDirectoryChangeNotifier? _notifier;
    private readonly IWindowsClipboardBackend _backend;
    private readonly object _sync = new();

    private ClipboardEntry? _entry;
    private uint _entrySequence;
    private bool _hasEntrySequence;
    private uint _probeSequence;
    private bool _hasProbeSequence;
    private ClipboardPasteKind _probeKind = ClipboardPasteKind.None;
    private long _fileCopyVersion;

    public AwWindowsClipboardService(
        IFileService fileService,
        IDirectoryChangeNotifier? notifier,
        IWindowsClipboardBackend backend)
    {
        _fileService = fileService ?? throw new ArgumentNullException(nameof(fileService));
        _notifier = notifier;
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    public Task<bool>? PendingFileCopy { get; private set; }

    public bool HasClipboardFiles
    {
        get
        {
            SyncEntryWithSequence();
            lock (_sync)
                return _entry is { IsEmpty: false };
        }
    }

    public bool HasPasteableContent
    {
        get
        {
            lock (_sync)
            {
                if (PendingFileCopy != null)
                    return true;
            }
            return GetPasteKind() != ClipboardPasteKind.None;
        }
    }

    public void CopyFiles(string[] paths) => SetClipboardEntry(paths, ClipboardOperation.Copy);

    public Task<bool> CopyFilesAsync(Func<Task<string[]>> prepare)
    {
        ArgumentNullException.ThrowIfNull(prepare);

        if (_backend.NeedsUiDispatch)
            return _backend.InvokeOnUiThreadAsync(() => CopyFilesAsync(prepare));

        long version;
        lock (_sync)
            version = ++_fileCopyVersion;

        var seq = _backend.GetSequenceNumber();
        var publishDone = false;
        var task = PublishAsync(version, seq);
        lock (_sync)
        {
            if (_fileCopyVersion == version && !publishDone)
                PendingFileCopy = task;
        }
        return task;

        async Task<bool> PublishAsync(long expectedVersion, uint expectedSeq)
        {
            await Task.Yield();
            try
            {
                var paths = await prepare();
                lock (_sync)
                {
                    if (_fileCopyVersion != expectedVersion)
                        return false;
                }
                if (_backend.GetSequenceNumber() != expectedSeq)
                    return false;

                CopyFiles(paths);
                return true;
            }
            finally
            {
                lock (_sync)
                {
                    publishDone = true;
                    if (_fileCopyVersion == expectedVersion)
                        PendingFileCopy = null;
                }
            }
        }
    }

    public void CutFiles(string[] paths, FileTag? sourceTag = null)
        => SetClipboardEntry(paths, ClipboardOperation.Cut, sourceTag);

    public async Task CopyTextAsync(string text)
    {
        var normalized = text ?? string.Empty;
        if (_backend.TryWriteText(normalized))
        {
            InvalidateInAppEntry();
            return;
        }

        if (await _backend.TryWriteTextFallbackAsync(normalized).ConfigureAwait(false))
        {
            InvalidateInAppEntry();
            return;
        }

        throw new InvalidOperationException("无法访问系统剪贴板");
    }

    public Task CopyImageAsync(byte[] pngBytes)
    {
        if (pngBytes == null || pngBytes.Length == 0)
            return Task.CompletedTask;

        if (_backend.TryWritePngImage(pngBytes))
            InvalidateInAppEntry();

        return Task.CompletedTask;
    }

    public async Task PasteFilesAsync(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            return;

        SyncEntryWithSequence();

        ClipboardEntry? entry;
        lock (_sync)
            entry = _entry;

        if (entry is not { IsEmpty: false })
        {
            TryAdoptExternalFiles();
            lock (_sync)
                entry = _entry;
        }

        if (entry is not { IsEmpty: false })
            return;

        var changedDirectories = new HashSet<string>(PlatformPath.Comparer);
        var completedCount = 0;

        try
        {
            foreach (var source in entry.SourcePaths)
            {
                if (entry.Operation == ClipboardOperation.Cut)
                {
                    await _fileService.MoveAsync(source, targetDirectory, overwrite: false).ConfigureAwait(false);
                    completedCount++;
                    changedDirectories.Add(targetDirectory);
                    var sourceParent = _fileService.GetParentPath(source);
                    if (!string.IsNullOrWhiteSpace(sourceParent))
                        changedDirectories.Add(sourceParent);
                }
                else
                {
                    await _fileService.CopyAsync(source, targetDirectory).ConfigureAwait(false);
                    completedCount++;
                    changedDirectories.Add(targetDirectory);
                }
            }

            if (entry.Operation == ClipboardOperation.Cut)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_entry, entry))
                        ClearLocked();
                }
            }
        }
        catch
        {
            if (entry.Operation == ClipboardOperation.Cut
                && completedCount > 0
                && completedCount < entry.SourcePaths.Count)
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_entry, entry))
                    {
                        _entry = new ClipboardEntry
                        {
                            SourcePaths = entry.SourcePaths.GetRange(completedCount, entry.SourcePaths.Count - completedCount),
                            Operation = ClipboardOperation.Cut,
                            SourceTag = entry.SourceTag
                        };
                    }
                }
            }
            throw;
        }
        finally
        {
            if (changedDirectories.Count > 0)
                _notifier?.NotifyChanged([.. changedDirectories]);
        }
    }

    public ClipboardPasteKind GetPasteKind()
    {
        var seq = SyncEntryWithSequence();
        lock (_sync)
        {
            if (_entry is { IsEmpty: false })
                return ClipboardPasteKind.InAppFiles;
            if (_hasProbeSequence && seq == _probeSequence)
                return _probeKind;
        }

        var kind = ProbeExternalKind();
        lock (_sync)
        {
            if (_entry is { IsEmpty: false } && (!_hasEntrySequence || _entrySequence == seq))
                return ClipboardPasteKind.InAppFiles;
            _probeKind = kind;
            _probeSequence = seq;
            _hasProbeSequence = true;
        }
        return kind;
    }

    public bool TryAdoptExternalFiles()
    {
        var seq = SyncEntryWithSequence();
        lock (_sync)
        {
            if (_entry is { IsEmpty: false } && _hasEntrySequence && _entrySequence == seq)
                return false;
        }

        if (!_backend.TryReadFiles(out var rawPaths, out var isCut))
            return false;

        var paths = NormalizePaths(rawPaths);
        if (paths.Length == 0 || seq != _backend.GetSequenceNumber())
            return false;

        lock (_sync)
        {
            _fileCopyVersion++;
            PendingFileCopy = null;
            _entry = new ClipboardEntry
            {
                SourcePaths = [.. paths],
                Operation = isCut ? ClipboardOperation.Cut : ClipboardOperation.Copy
            };
            _entrySequence = seq;
            _hasEntrySequence = true;
            _hasProbeSequence = false;
        }
        return true;
    }

    public ClipboardImageData? ReadExternalImage()
    {
        var png = _backend.TryReadImageAsPng();
        return png is { Length: > 0 } ? new ClipboardImageData(png, ".png") : null;
    }

    public ClipboardEntry? GetClipboardEntry()
    {
        SyncEntryWithSequence();
        lock (_sync)
            return _entry;
    }

    public void Clear()
    {
        lock (_sync)
            ClearLocked();
    }

    private void SetClipboardEntry(string[]? paths, ClipboardOperation operation, FileTag? sourceTag = null)
    {
        var selectedPaths = NormalizePaths(paths);
        var nextEntry = selectedPaths.Length == 0
            ? null
            : new ClipboardEntry
            {
                SourcePaths = [.. selectedPaths],
                Operation = operation,
                SourceTag = sourceTag
            };

        long writeVersion;
        lock (_sync)
        {
            writeVersion = ++_fileCopyVersion;
            PendingFileCopy = null;
            _entry = nextEntry;
            _hasEntrySequence = false;
            _hasProbeSequence = false;
        }

        if (selectedPaths.Length > 0 && _backend.TryWriteFiles(selectedPaths, operation == ClipboardOperation.Cut))
        {
            var seq = _backend.GetSequenceNumber();
            lock (_sync)
            {
                if (_fileCopyVersion == writeVersion && ReferenceEquals(_entry, nextEntry))
                {
                    _entrySequence = seq;
                    _hasEntrySequence = true;
                }
            }
        }
    }

    private uint SyncEntryWithSequence()
    {
        var seq = _backend.GetSequenceNumber();
        lock (_sync)
        {
            if (_hasEntrySequence && seq != _entrySequence)
            {
                _entry = null;
                _hasEntrySequence = false;
            }
        }
        return seq;
    }

    private void InvalidateInAppEntry()
    {
        lock (_sync)
            ClearLocked();
    }

    private void ClearLocked()
    {
        _fileCopyVersion++;
        PendingFileCopy = null;
        _entry = null;
        _hasEntrySequence = false;
        _hasProbeSequence = false;
    }

    private ClipboardPasteKind ProbeExternalKind()
    {
        if (_backend.HasFiles())
            return ClipboardPasteKind.ExternalFiles;
        if (_backend.HasImage())
            return ClipboardPasteKind.Image;
        return ClipboardPasteKind.None;
    }

    private static string[] NormalizePaths(string[]? paths)
    {
        if (paths == null || paths.Length == 0)
            return [];

        return paths
            .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
            .Distinct(PlatformPath.Comparer)
            .ToArray();
    }
}
