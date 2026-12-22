using Avalonia.Controls;
using Avalonia.Input;
using MacExplorer.Models;

namespace MacExplorer.Services.Preview;

internal enum PreviewHostKind
{
    FullOverlay,
    CompactOverlay,
    Gallery,
    InfoPanel,
    ColumnInline,
    ContentMatch
}

internal enum NativePreviewCategory
{
    Document,
    Pdf,
    Video,
    Audio,
    Other
}

internal enum PreviewLayerKind
{
    None,
    BuiltInMindMap,
    BuiltInMarkdown,
    BuiltInDiff,
    BuiltInText,
    BuiltInImage,
    BuiltInArchiveSummary,
    SystemNative,
    PluginPaged,
    ThumbnailFallback,
    Unavailable
}

internal enum PreviewOutcomeKind
{
    Ready,
    PendingAsync,
    Unsupported,
    BuiltInTerminalError,
    Failed
}

internal static class PreviewLimits
{
    public const int DefaultMaxPluginPreviewFileMb = 64;
    public const long DefaultMaxPluginPreviewFileBytes = DefaultMaxPluginPreviewFileMb * 1024L * 1024L;
    public const long MaxTextPreviewBytes = 2L * 1024 * 1024;
    public const int MaxEncodedImageBytes = BoundedImageDecoder.MaxEncodedBytes;
    public const int MaxPreviewPages = 10_000;
    public const int MaxPreviewProvidersPerPlugin = 8;
    public const int MaxExtensionsPerProvider = 32;
    public const int MinPriority = -100;
    public const int MaxPriority = 100;
    public const int MinPreviewFileMb = 1;
    public const int MaxPreviewFileMb = 64;
    public const int MaxMemoryPagesPerHost = 6;
    public const long MaxMemoryBitmapBytesPerHost = 32L * 1024 * 1024;
    public const long MaxDiskCacheBytes = 128L * 1024 * 1024;
    public const int DiskCacheTtlDays = 7;
    public const int MaxConcurrentPreviewWorkers = 2;
    public static readonly TimeSpan WorkerIdleTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan PluginOpenTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan PluginRenderTimeout = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan PluginCloseTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ImageDecodeTimeout = TimeSpan.FromSeconds(5);
}

internal readonly record struct PreviewScrollBarPalette(double Width, uint Thumb, uint Hover, uint Pressed);

internal readonly record struct PreviewOutcome(
    PreviewOutcomeKind Kind,
    string? MessageKey = null,
    string? FallbackMessage = null,
    bool CanRetry = false,
    bool OfferPluginSearch = false)
{
    public static PreviewOutcome Ready { get; } = new(PreviewOutcomeKind.Ready);
    public static PreviewOutcome PendingAsync { get; } = new(PreviewOutcomeKind.PendingAsync);
    public static PreviewOutcome Unsupported { get; } = new(PreviewOutcomeKind.Unsupported);

    public static PreviewOutcome Terminal(string messageKey, string fallbackMessage, bool canRetry = false)
        => new(PreviewOutcomeKind.BuiltInTerminalError, messageKey, fallbackMessage, canRetry, OfferPluginSearch: false);

    public static PreviewOutcome Failed(string messageKey, string fallbackMessage, bool canRetry = true, bool offerPluginSearch = false)
        => new(PreviewOutcomeKind.Failed, messageKey, fallbackMessage, canRetry, offerPluginSearch);
}

internal sealed record PreviewRequest(
    FileSystemEntry Entry,
    string ResolvedPath,
    string DisplayExtension,
    PreviewHostKind HostKind,
    bool NavigationKeysEnabled,
    int MaxPixels,
    bool IsDarkTheme,
    double RenderScaling,
    int TargetWidthPx,
    int TargetHeightPx,
    TopLevel? OwnerTopLevel,
    bool SquareCorners = false);

internal interface INativeEmbeddedPreviewView : IDisposable
{
    Control View { get; }
    bool IsReady { get; }
    bool RequiresBottomToolbarInset { get; }
    PreviewOutcome? InitialOutcome => null;
    event Action<Key>? KeyForwarded;
    event Action<PreviewOutcome>? StateChanged;
    void SetOccluded(bool occluded);
    void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null);
    void UpdateViewport(double widthDip, double heightDip, double renderScaling);
    void RestoreHostFocus(TopLevel? topLevel);
    void NavigateTo(int page, string? query);
    void Play();
}

internal interface INativeEmbeddedPreviewService
{
    bool CanPreview(string filePath, string displayExtension, PreviewHostKind hostKind);
    Task<INativeEmbeddedPreviewView?> TryCreateAsync(PreviewRequest request, CancellationToken token);
}
