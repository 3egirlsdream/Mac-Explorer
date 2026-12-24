#if WINDOWS
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services.Preview;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows embedded native preview service:
/// 1. Zero-dependency WinRT Windows.Data.Pdf renderer for PDF documents (pure Avalonia bitmaps,
///    no prevhost.exe HWND airspace or mixed-DPI scaling issues; returns null on failure so the
///    host falls through like any unsupported format).
/// 2. Out-of-process Shell IPreviewHandler via Prevhost.exe for non-PDF formats.
/// Returns null for unsupported formats so the coordinator falls through to WASM preview plugins or thumbnails.
/// </summary>
internal sealed class WindowsEmbeddedPreviewService : INativeEmbeddedPreviewService
{
    public bool CanPreview(string filePath, string displayExtension, PreviewHostKind hostKind)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(filePath))
            return false;

        if (PreviewFileClassifier.IsPdf(displayExtension))
            return true;

        return WindowsPreviewHandlerHost.TryResolveHandlerClsid(displayExtension, out _);
    }

    public async Task<INativeEmbeddedPreviewView?> TryCreateAsync(PreviewRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || token.IsCancellationRequested || !File.Exists(request.ResolvedPath))
            return null;

        // 1. Always prefer built-in Windows.Data.Pdf for PDF (pure Avalonia bitmaps, no HWND airspace
        //    and no prevhost.exe mixed-DPI shrinkage). Do not fall back to prevhost.exe on failure.
        if (PreviewFileClassifier.IsPdf(request.DisplayExtension))
            return await TryCreatePdfFallbackAsync(request, token);

        // 2. Use registered out-of-proc IPreviewHandler (Prevhost.exe) for non-PDF formats.
        if (WindowsPreviewHandlerHost.TryResolveHandlerClsid(request.DisplayExtension, out var clsid))
        {
            return new WindowsPreviewHandlerHost.WindowsPreviewHandlerView(
                clsid,
                request.ResolvedPath,
                request.NavigationKeysEnabled,
                request.TargetWidthPx,
                request.TargetHeightPx);
        }

        return null;
    }

    internal static async Task<INativeEmbeddedPreviewView?> TryCreatePdfFallbackAsync(PreviewRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || !PreviewFileClassifier.IsPdf(request.DisplayExtension))
            return null;

        bool locked = false;
        var session = await Task.Run(
            () => WindowsPdfPreviewNative.PdfSession.TryOpen(request.ResolvedPath, token, out locked),
            token);
        if (token.IsCancellationRequested)
        {
            session?.Dispose();
            return null;
        }
        if (!locked && session == null)
            return null;

        INativeEmbeddedPreviewView? CreateView()
        {
            if (token.IsCancellationRequested)
            {
                session?.Dispose();
                return null;
            }
            if (locked)
            {
                session?.Dispose();
                return new LockedPdfPreviewPlaceholder();
            }
            return new WindowsPdfPreviewNative.WindowsPdfPreviewView(session!, request.MaxPixels);
        }

        if (Dispatcher.UIThread.CheckAccess())
            return CreateView();
        return await Dispatcher.UIThread.InvokeAsync(CreateView);
    }

    private sealed class LockedPdfPreviewPlaceholder : INativeEmbeddedPreviewView
    {
        public Control View { get; } = new Border { IsVisible = false };
        public bool IsReady => false;
        public bool RequiresBottomToolbarInset => false;
        public PreviewOutcome? InitialOutcome { get; } = PreviewOutcome.Terminal("ui.preview-pdf-locked", "此 PDF 已加密，请解锁后预览");
        public event Action<Key>? KeyForwarded { add { } remove { } }
        public event Action<PreviewOutcome>? StateChanged { add { } remove { } }
        public void SetOccluded(bool occluded) { }
        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null) { }
        public void UpdateViewport(double widthDip, double heightDip, double renderScaling) { }
        public void RestoreHostFocus(TopLevel? topLevel) { }
        public void NavigateTo(int page, string? query) { }
        public void Play() { }
        public void Dispose() { }
    }
}
#endif
