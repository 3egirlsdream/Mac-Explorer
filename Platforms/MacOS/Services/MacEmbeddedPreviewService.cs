using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Preview;

namespace MacExplorer.Platforms.MacOS.Services;

internal sealed class MacEmbeddedPreviewService : INativeEmbeddedPreviewService
{
    public bool CanPreview(string filePath, string displayExtension, PreviewHostKind hostKind)
    {
        if (!OperatingSystem.IsMacOS() || string.IsNullOrWhiteSpace(filePath))
            return false;

        if (PreviewFileClassifier.IsDocument(displayExtension))
            return true;

        var isVideo = MacExplorer.Services.Impl.FileIconResolver.ResolveIconKey(displayExtension, filePath) == "file-video";
        if (isVideo)
            return hostKind != PreviewHostKind.Gallery;

        return false;
    }

    public Task<INativeEmbeddedPreviewView?> TryCreateAsync(PreviewRequest request, CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS() || token.IsCancellationRequested)
            return Task.FromResult<INativeEmbeddedPreviewView?>(null);

        if (request.OwnerTopLevel?.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle)
            return Task.FromResult<INativeEmbeddedPreviewView?>(null);

        if (PreviewFileClassifier.IsDocument(request.DisplayExtension))
            return Task.FromResult<INativeEmbeddedPreviewView?>(CreateDocumentView(request));

        var isVideo = PreviewFileClassifier.IsVideo(request.Entry);
        if (isVideo && request.HostKind != PreviewHostKind.Gallery)
            return Task.FromResult<INativeEmbeddedPreviewView?>(CreateVideoView(request, autoPlay: false));

        return Task.FromResult<INativeEmbeddedPreviewView?>(null);
    }

    internal static INativeEmbeddedPreviewView? CreateVideoViewForGallery(PreviewRequest request)
    {
        if (!OperatingSystem.IsMacOS())
            return null;
        if (request.OwnerTopLevel?.TryGetPlatformHandle() is not IMacOSTopLevelPlatformHandle)
            return null;
        return CreateVideoView(request, autoPlay: true);
    }

    private static INativeEmbeddedPreviewView? CreateDocumentView(PreviewRequest request)
    {
        MacDocumentEmbeddedView? wrapper = null;
        var host = new DocumentPreviewHost(
            key => wrapper?.RaiseKey(key),
            squareCorners: request.SquareCorners);
        try
        {
            var isPdf = PreviewFileClassifier.IsPdf(request.DisplayExtension);
            var result = host.Load(request.ResolvedPath, isPdf, request.NavigationKeysEnabled);
            if (result == 2)
            {
                host.Dispose();
                return new TerminalPreviewResultView(
                    PreviewOutcome.Terminal("ui.preview-pdf-locked", "此 PDF 已加密，请解锁后预览"));
            }
            if (result != 1)
            {
                host.Dispose();
                return null;
            }
            wrapper = new MacDocumentEmbeddedView(host);
            return wrapper;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Native document preview: {ex.Message}");
            host.Dispose();
            return null;
        }
    }

    private static INativeEmbeddedPreviewView? CreateVideoView(PreviewRequest request, bool autoPlay)
    {
        MacVideoEmbeddedView? wrapper = null;
        var host = new VideoPreviewHost(
            key => wrapper?.RaiseKey(key),
            loaded => wrapper?.HandleLoaded(loaded, autoPlay),
            squareCorners: request.SquareCorners)
        {
            IsVisible = false
        };
        try
        {
            wrapper = new MacVideoEmbeddedView(host);
            host.Load(request.ResolvedPath);
            return wrapper;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Native video preview: {ex.Message}");
            host.Dispose();
            return null;
        }
    }

    private sealed class TerminalPreviewResultView(PreviewOutcome outcome) : INativeEmbeddedPreviewView
    {
        public Control View { get; } = new Border { IsVisible = false };
        public bool IsReady => false;
        public bool RequiresBottomToolbarInset => false;
        public PreviewOutcome? InitialOutcome { get; } = outcome;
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

    private sealed class MacDocumentEmbeddedView(DocumentPreviewHost host) : INativeEmbeddedPreviewView
    {
        private bool _disposed;
        public Control View => host;
        public bool IsReady => !_disposed;
        public bool RequiresBottomToolbarInset => true;
        public event Action<Key>? KeyForwarded;
        public event Action<PreviewOutcome>? StateChanged;

        internal void RaiseKey(Key key) => KeyForwarded?.Invoke(key);
        internal void NotifyReady() => StateChanged?.Invoke(PreviewOutcome.Ready);

        public void SetOccluded(bool occluded)
        {
            if (!_disposed) host.SetOccluded(occluded);
        }

        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null)
        {
            if (!_disposed) host.RefreshAppearance();
        }

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling) { }
        public void RestoreHostFocus(TopLevel? topLevel) { }
        public void NavigateTo(int page, string? query)
        {
            if (!_disposed) host.NavigateTo(page, query ?? string.Empty);
        }
        public void Play() { }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            KeyForwarded = null;
            StateChanged = null;
            host.Dispose();
        }
    }

    private sealed class MacVideoEmbeddedView(VideoPreviewHost host) : INativeEmbeddedPreviewView
    {
        private bool _disposed;
        private bool _ready;
        private bool _occluded;

        public Control View => host;
        public bool IsReady => !_disposed && _ready;
        public bool RequiresBottomToolbarInset => true;
        public event Action<Key>? KeyForwarded;
        public event Action<PreviewOutcome>? StateChanged;

        internal void RaiseKey(Key key) => KeyForwarded?.Invoke(key);

        internal void HandleLoaded(bool loaded, bool autoPlay)
        {
            if (_disposed) return;
            if (!loaded)
            {
                _ready = false;
                host.SetOccluded(true);
                StateChanged?.Invoke(PreviewOutcome.Failed("ui.preview-video-unplayable", "无法播放此视频", canRetry: false));
                return;
            }
            _ready = true;
            host.SetOccluded(_occluded);
            if (autoPlay && !_occluded) host.Play();
            StateChanged?.Invoke(PreviewOutcome.Ready);
        }

        public void SetOccluded(bool occluded)
        {
            _occluded = occluded;
            if (!_disposed) host.SetOccluded(occluded || !_ready);
        }

        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null)
        {
            if (!_disposed) host.RefreshAppearance();
        }

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling) { }
        public void RestoreHostFocus(TopLevel? topLevel) { }
        public void NavigateTo(int page, string? query) { }
        public void Play()
        {
            if (!_disposed && _ready) host.Play();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            KeyForwarded = null;
            StateChanged = null;
            host.Dispose();
        }
    }
}
