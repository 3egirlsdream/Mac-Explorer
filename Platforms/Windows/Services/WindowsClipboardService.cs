using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Full Win32 clipboard service with bidirectional CF_HDROP + Preferred DropEffect (Copy/Cut),
/// PNG/CF_DIB image clipboard support, and GetClipboardSequenceNumber() change tracking.
/// </summary>
public sealed class WindowsClipboardService : IClipboardService
{
    private readonly IFileService _fileService;
    private ClipboardEntry? _entry;
    private uint _entrySequence;
    private bool _hasEntrySequence;
    private uint _probeSequence;
    private bool _hasProbeSequence;
    private ClipboardPasteKind _probeKind = ClipboardPasteKind.None;
    private long _fileCopyVersion;

    public WindowsClipboardService(IFileService fileService)
    {
        _fileService = fileService;
    }

    public Task<bool>? PendingFileCopy { get; private set; }

    public bool HasClipboardFiles => _entry is { IsEmpty: false };

    public bool HasPasteableContent => PendingFileCopy != null || GetPasteKind() != ClipboardPasteKind.None;

    public void CopyFiles(string[] paths) => SetClipboardEntry(paths, ClipboardOperation.Copy);

    public Task<bool> CopyFilesAsync(Func<Task<string[]>> prepare)
    {
        if (OperatingSystem.IsWindows() && Dispatcher.UIThread != null && !Dispatcher.UIThread.CheckAccess() && Application.Current != null)
            return Dispatcher.UIThread.InvokeAsync(() => CopyFilesAsync(prepare));

        var version = ++_fileCopyVersion;
        var seq = WindowsClipboardNative.GetSequenceNumber();
        return PendingFileCopy = PublishAsync();

        async Task<bool> PublishAsync()
        {
            await Task.Yield();
            try
            {
                var paths = await prepare();
                if (_fileCopyVersion != version || WindowsClipboardNative.GetSequenceNumber() != seq)
                    return false;
                CopyFiles(paths);
                return true;
            }
            finally
            {
                if (_fileCopyVersion == version)
                    PendingFileCopy = null;
            }
        }
    }

    public void CutFiles(string[] paths, FileTag? sourceTag = null) => SetClipboardEntry(paths, ClipboardOperation.Cut, sourceTag);

    public async Task CopyTextAsync(string text)
    {
        if (WindowsClipboardNative.TryWriteText(text))
        {
            InvalidateInAppEntry();
            return;
        }

        var topLevel = ResolveTopLevel();
        if (topLevel?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
            InvalidateInAppEntry();
        }
    }

    public Task CopyImageAsync(byte[] pngBytes)
    {
        if (pngBytes == null || pngBytes.Length == 0)
            return Task.CompletedTask;

        if (WindowsClipboardNative.TryWritePngImage(pngBytes))
            InvalidateInAppEntry();

        return Task.CompletedTask;
    }

    public async Task PasteFilesAsync(string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(targetDirectory))
            return;

        if (_entry is not { IsEmpty: false })
            TryAdoptExternalFiles();

        if (_entry is not { IsEmpty: false } entry)
            return;

        foreach (var source in entry.SourcePaths)
        {
            if (entry.Operation == ClipboardOperation.Cut)
                await _fileService.MoveAsync(source, targetDirectory);
            else
                await _fileService.CopyAsync(source, targetDirectory);
        }

        if (entry.Operation == ClipboardOperation.Cut)
            Clear();
    }

    public ClipboardPasteKind GetPasteKind()
    {
        var seq = WindowsClipboardNative.GetSequenceNumber();
        if (_entry is { IsEmpty: false } && _hasEntrySequence && seq == _entrySequence)
            return ClipboardPasteKind.InAppFiles;

        if (_hasEntrySequence && seq != _entrySequence)
        {
            // A newer external clipboard write supersedes any earlier in-app Copy/Cut.
            _entry = null;
            _hasEntrySequence = false;
        }
        else if (_entry is { IsEmpty: false })
        {
            return ClipboardPasteKind.InAppFiles;
        }

        if (!_hasProbeSequence || seq != _probeSequence)
        {
            _probeKind = ProbeExternalKind();
            _probeSequence = seq;
            _hasProbeSequence = true;
        }

        return _probeKind;
    }

    public bool TryAdoptExternalFiles()
    {
        var seq = WindowsClipboardNative.GetSequenceNumber();
        if (_entry is { IsEmpty: false } && _hasEntrySequence && _entrySequence == seq)
            return false;

        if (!WindowsClipboardNative.TryReadFiles(out var rawPaths, out var isCut))
            return false;

        var paths = rawPaths
            .Where(Path.IsPathFullyQualified)
            .Distinct(PlatformPath.Comparer)
            .ToArray();
        if (paths.Length == 0 || seq != WindowsClipboardNative.GetSequenceNumber())
            return false;

        _entry = new ClipboardEntry
        {
            SourcePaths = paths.ToList(),
            Operation = isCut ? ClipboardOperation.Cut : ClipboardOperation.Copy
        };
        _entrySequence = seq;
        _hasEntrySequence = true;
        return true;
    }

    public ClipboardImageData? ReadExternalImage()
    {
        var png = WindowsClipboardNative.TryReadImageAsPng();
        return png is { Length: > 0 } ? new ClipboardImageData(png, ".png") : null;
    }

    public ClipboardEntry? GetClipboardEntry()
    {
        var seq = WindowsClipboardNative.GetSequenceNumber();
        if (_hasEntrySequence && seq != _entrySequence)
        {
            _entry = null;
            _hasEntrySequence = false;
        }
        return _entry;
    }

    public void Clear()
    {
        _fileCopyVersion++;
        PendingFileCopy = null;
        _entry = null;
        _hasEntrySequence = false;
        _hasProbeSequence = false;
    }

    private void SetClipboardEntry(string[] paths, ClipboardOperation operation, FileTag? sourceTag = null)
    {
        _fileCopyVersion++;
        PendingFileCopy = null;

        var selectedPaths = paths
            .Where(Path.IsPathFullyQualified)
            .Distinct(PlatformPath.Comparer)
            .ToArray();

        _entry = selectedPaths.Length == 0
            ? null
            : new ClipboardEntry
            {
                SourcePaths = selectedPaths.ToList(),
                Operation = operation,
                SourceTag = sourceTag
            };
        _hasEntrySequence = false;
        _hasProbeSequence = false;

        if (selectedPaths.Length > 0 && WindowsClipboardNative.TryWriteFiles(selectedPaths, operation == ClipboardOperation.Cut))
        {
            _entrySequence = WindowsClipboardNative.GetSequenceNumber();
            _hasEntrySequence = true;
        }
    }

    private void InvalidateInAppEntry()
    {
        _entry = null;
        _hasEntrySequence = false;
        _hasProbeSequence = false;
    }

    private static ClipboardPasteKind ProbeExternalKind()
    {
        if (WindowsClipboardNative.HasFiles())
            return ClipboardPasteKind.ExternalFiles;
        if (WindowsClipboardNative.HasImage())
            return ClipboardPasteKind.Image;
        return ClipboardPasteKind.None;
    }

    private static TopLevel? ResolveTopLevel()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            return desktop.Windows.LastOrDefault(w => w.IsActive) ?? desktop.MainWindow ?? desktop.Windows.LastOrDefault();
        return null;
    }
}
