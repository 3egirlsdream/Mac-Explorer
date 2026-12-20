using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Search;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsNativeContextMenuService : INativeContextMenuService
{
    public void ShowContextMenu(IReadOnlyList<ContextMenuAction> actions, double webViewX, double webViewY) { }
}

/// <summary>
/// SQLite-backed tags work natively on Windows without macOS Finder xattr sidecars.
/// </summary>
public sealed class WindowsFileTagStore : IFileTagStore
{
    public bool IsSupported => false;

    public Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<NativeFileTag>>([]);

    public Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

public sealed class WindowsFinderTagQueryService : IFinderTagQueryService
{
    public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>
/// Milestone 0 stub (implemented via PDFium + Windows.Media.Ocr in M4).
/// </summary>
public sealed class WindowsPdfTextExtractionService : IPdfTextExtractionService
{
    public Task<IReadOnlyList<RecognizedText>> ExtractAsync(string filePath,
        IProgress<PdfAnalysisProgress>? progress = null, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RecognizedText>>([]);
}

/// <summary>
/// AirDrop is macOS-only; Windows uses LocalSend + Windows Share (added in M4).
/// </summary>
public sealed class WindowsAirDropService : IAirDropService
{
    public bool IsSupported => false;
    public Task SendAsync(Window? owner, IReadOnlyList<string> paths) => Task.CompletedTask;
}

/// <summary>
/// Windows DWM window chrome adapter.
/// </summary>
public sealed class WindowsWindowChromeAdapter : IWindowChromeAdapter
{
    public bool PrefersReducedMotion => Windowing.WindowsWindowChrome.PrefersReducedMotion;
    public bool UsesRightSideWindowControls => true;
    public double GetDisplayRefreshRate(Window? window) => Windowing.WindowsWindowChrome.GetDisplayRefreshRate(window);
    public void PrepareWindow(Window window) { }
    public void ApplyChrome(Window window) => Windowing.WindowsWindowChrome.ApplyChrome(window);
    public bool TryToggleMaximize(Window window, bool currentlyMaximized, bool animate, Action<bool>? onCompleted = null)
    {
        var nextMaximized = !currentlyMaximized;
        window.WindowState = nextMaximized ? WindowState.Maximized : WindowState.Normal;
        onCompleted?.Invoke(nextMaximized);
        return true;
    }
}
