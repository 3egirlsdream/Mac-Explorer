using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.Models;
using MacExplorer.Services.Preview;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Native preview backend category supported inside AwAUI <see cref="Views.InfoPanelView"/>
/// for both <see cref="PreviewHostKind.InfoPanel"/> and <see cref="PreviewHostKind.ColumnInline"/>,
/// mirroring the legacy Avalonia <see cref="INativeEmbeddedPreviewService"/> capabilities on
/// Windows (<see cref="AwWindowsShellPreview"/> + <see cref="WindowsPdfPages"/>) and macOS
/// (<see cref="AwDocumentPreviewHost"/> + <see cref="AwVideoPreviewHost"/>).
/// </summary>
internal enum InfoPanelNativePreviewKind
{
    None,
    WindowsPdf,
    WindowsShell,
    MacPdf,
    MacDocument,
    MacVideo
}

internal sealed record InfoPanelNativePreviewRequest(
    FileSystemEntry Entry,
    string FilePath,
    string DisplayExtension,
    PreviewHostKind HostKind,
    InfoPanelNativePreviewKind Kind,
    bool NavigationKeysEnabled,
    bool IsOccluded,
    bool IsExpanded,
    bool IsDarkTheme,
    double CornerRadius,
    int MaxPixels);

internal interface IInfoPanelNativePreviewHandle : IDisposable
{
    InfoPanelNativePreviewKind Kind { get; }
    InfoPanelNativePreviewRequest Request { get; }
    Node ViewNode { get; }
    PreviewOutcome? InitialOutcome { get; }
    event Action<PreviewOutcome>? OutcomeChanged;
    void SetOccluded(bool occluded);
    void UpdateAppearance(bool isDark, double cornerRadius);
    void UpdateViewport(double widthDip, double heightDip, double renderScaling);
}

internal interface IInfoPanelNativePreviewProvider
{
    bool HasPotentialCandidate(FileSystemEntry entry, string displayExtension, PreviewHostKind hostKind);

    Task<InfoPanelNativePreviewKind> ProbeAsync(
        FileSystemEntry entry,
        string filePath,
        string displayExtension,
        PreviewHostKind hostKind,
        CancellationToken cancellationToken);

    IInfoPanelNativePreviewHandle? TryCreate(InfoPanelNativePreviewRequest request);
}

/// <summary>
/// Default cross-platform native preview capability router for InfoPanel and ColumnInline:
/// - Windows: WinRT Windows.Data.Pdf (<see cref="WindowsPdfPages"/>) for PDF (never prevhost.exe)
///   and out-of-proc Shell IPreviewHandler (<see cref="AwWindowsShellPreview"/>) for registered
///   non-PDF formats such as RTF and Office documents, strictly with <c>NavigationKeys = false</c>.
/// - macOS: PDFKit / Quick Look (<see cref="AwDocumentPreviewHost"/>) for legacy
///   <see cref="PreviewFileClassifier.IsDocument"/> extensions with <c>NavigationKeys = false</c>,
///   and AVKit (<see cref="AwVideoPreviewHost"/>) with <c>AutoPlay = false</c> for videos when
///   <see cref="PreviewHostKind"/> is not <see cref="PreviewHostKind.Gallery"/>.
/// </summary>
internal sealed class InfoPanelNativePreviewProvider : IInfoPanelNativePreviewProvider
{
    public static InfoPanelNativePreviewProvider Default { get; } = new();

    private readonly Func<bool> _isWindows;
    private readonly Func<bool> _isMacOS;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string, bool> _canPreviewWindowsShell;
    private readonly Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?> _createWindowsPdf;
    private readonly Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?> _createWindowsShell;
    private readonly Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?> _createMacDocument;
    private readonly Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?> _createMacVideo;

    public InfoPanelNativePreviewProvider()
        : this(
            isWindows: OperatingSystem.IsWindows,
            isMacOS: OperatingSystem.IsMacOS,
            fileExists: File.Exists,
            canPreviewWindowsShell: AwWindowsShellPreview.CanPreview,
            createWindowsPdf: static req => new WindowsPdfNativePreviewHandle(req),
            createWindowsShell: static req => new WindowsShellNativePreviewHandle(req),
            createMacDocument: static req => new MacDocumentNativePreviewHandle(req),
            createMacVideo: static req => new MacVideoNativePreviewHandle(req))
    {
    }

    internal InfoPanelNativePreviewProvider(
        Func<bool> isWindows,
        Func<bool> isMacOS,
        Func<string, bool> fileExists,
        Func<string, string, bool> canPreviewWindowsShell,
        Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?>? createWindowsPdf = null,
        Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?>? createWindowsShell = null,
        Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?>? createMacDocument = null,
        Func<InfoPanelNativePreviewRequest, IInfoPanelNativePreviewHandle?>? createMacVideo = null)
    {
        _isWindows = isWindows ?? throw new ArgumentNullException(nameof(isWindows));
        _isMacOS = isMacOS ?? throw new ArgumentNullException(nameof(isMacOS));
        _fileExists = fileExists ?? throw new ArgumentNullException(nameof(fileExists));
        _canPreviewWindowsShell = canPreviewWindowsShell ?? throw new ArgumentNullException(nameof(canPreviewWindowsShell));
        _createWindowsPdf = createWindowsPdf ?? (static req => new WindowsPdfNativePreviewHandle(req));
        _createWindowsShell = createWindowsShell ?? (static req => new WindowsShellNativePreviewHandle(req));
        _createMacDocument = createMacDocument ?? (static req => new MacDocumentNativePreviewHandle(req));
        _createMacVideo = createMacVideo ?? (static req => new MacVideoNativePreviewHandle(req));
    }

    public bool HasPotentialCandidate(FileSystemEntry entry, string displayExtension, PreviewHostKind hostKind)
    {
        if (entry == null || entry.IsDirectory)
            return false;

        var ext = NormalizeExtension(entry.FullPath, displayExtension);
        if (string.IsNullOrEmpty(ext))
            return false;

        if (_isWindows())
            return true;

        if (_isMacOS())
        {
            if (PreviewFileClassifier.IsDocument(ext))
                return true;
            if (PreviewFileClassifier.IsVideo(entry))
                return hostKind != PreviewHostKind.Gallery;
        }

        return false;
    }

    public Task<InfoPanelNativePreviewKind> ProbeAsync(
        FileSystemEntry entry,
        string filePath,
        string displayExtension,
        PreviewHostKind hostKind,
        CancellationToken cancellationToken)
    {
        if (entry == null || entry.IsDirectory || string.IsNullOrWhiteSpace(filePath))
            return Task.FromResult(InfoPanelNativePreviewKind.None);

        var ext = NormalizeExtension(filePath, displayExtension);
        if (string.IsNullOrEmpty(ext) || !HasPotentialCandidate(entry, ext, hostKind))
            return Task.FromResult(InfoPanelNativePreviewKind.None);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_fileExists(filePath))
                return InfoPanelNativePreviewKind.None;

            cancellationToken.ThrowIfCancellationRequested();

            if (_isWindows())
            {
                if (PreviewFileClassifier.IsPdf(ext))
                    return InfoPanelNativePreviewKind.WindowsPdf;
                return _canPreviewWindowsShell(filePath, ext)
                    ? InfoPanelNativePreviewKind.WindowsShell
                    : InfoPanelNativePreviewKind.None;
            }

            if (_isMacOS())
            {
                if (PreviewFileClassifier.IsDocument(ext))
                    return PreviewFileClassifier.IsPdf(ext)
                        ? InfoPanelNativePreviewKind.MacPdf
                        : InfoPanelNativePreviewKind.MacDocument;
                if (PreviewFileClassifier.IsVideo(entry) && hostKind != PreviewHostKind.Gallery)
                    return InfoPanelNativePreviewKind.MacVideo;
            }

            return InfoPanelNativePreviewKind.None;
        }, cancellationToken);
    }

    public IInfoPanelNativePreviewHandle? TryCreate(InfoPanelNativePreviewRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.FilePath))
            return null;

        return request.Kind switch
        {
            InfoPanelNativePreviewKind.WindowsPdf => _createWindowsPdf(request),
            InfoPanelNativePreviewKind.WindowsShell => _createWindowsShell(request),
            InfoPanelNativePreviewKind.MacPdf or InfoPanelNativePreviewKind.MacDocument => _createMacDocument(request),
            InfoPanelNativePreviewKind.MacVideo => _createMacVideo(request),
            _ => null
        };
    }

    internal static string NormalizeExtension(string? filePath, string? displayExtension)
    {
        var ext = !string.IsNullOrWhiteSpace(displayExtension)
            ? displayExtension.Trim()
            : Path.GetExtension(filePath ?? string.Empty);
        if (string.IsNullOrEmpty(ext))
            return string.Empty;
        if (ext[0] != '.')
            ext = "." + ext;
        return ext.ToLowerInvariant();
    }
}

internal sealed class WindowsShellNativePreviewHandle : IInfoPanelNativePreviewHandle
{
    private static long s_nextInstanceId;
    private readonly AwWindowsShellPreview _preview;
    private bool _disposed;

    public InfoPanelNativePreviewKind Kind => InfoPanelNativePreviewKind.WindowsShell;
    public InfoPanelNativePreviewRequest Request { get; }
    public Node ViewNode => _preview;
    public PreviewOutcome? InitialOutcome => null;
    public event Action<PreviewOutcome>? OutcomeChanged;

    internal AwWindowsShellPreview PreviewComponent => _preview;

    public WindowsShellNativePreviewHandle(
        InfoPanelNativePreviewRequest request,
        IWindowsShellPreviewBackend? backendOverride = null,
        Func<IntPtr>? hostParentHwndProvider = null,
        Action<Action>? uiDispatcher = null)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        var instanceId = Interlocked.Increment(ref s_nextInstanceId);
        _preview = backendOverride != null
            ? new AwWindowsShellPreview(
                request.FilePath,
                request.DisplayExtension,
                onFailure: OnPreviewFailed,
                onKey: null,
                backend: backendOverride,
                hostParentHwndProvider: hostParentHwndProvider,
                uiDispatcher: uiDispatcher)
            : new AwWindowsShellPreview(
                request.FilePath,
                request.DisplayExtension,
                onFailure: OnPreviewFailed,
                onKey: null);

        _preview.Key = $"info-win-shell:{instanceId}";
        _preview.NavigationKeys = request.NavigationKeysEnabled;
        _preview.IsOccluded = request.IsOccluded;
        _preview.SquareCorners = false;
        _preview.CornerRadius = request.CornerRadius;
    }

    private void OnPreviewFailed()
    {
        if (_disposed) return;
        OutcomeChanged?.Invoke(PreviewOutcome.Failed("preview.unavailable", "暂时无法预览此文件", canRetry: false));
    }

    public void SetOccluded(bool occluded)
    {
        if (!_disposed)
            _preview.SetOccluded(occluded);
    }

    public void UpdateAppearance(bool isDark, double cornerRadius)
    {
        // Windows IPreviewHandler owns its own rendering surface; never reload on theme toggle.
    }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
        if (!_disposed && widthDip > 1.0 && heightDip > 1.0)
            _preview.UpdateViewport(widthDip, heightDip, renderScaling);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OutcomeChanged = null;
        _preview.Dispose();
    }
}

internal sealed class WindowsPdfNativePreviewHandle : IInfoPanelNativePreviewHandle
{
    private static long s_nextInstanceId;
    private readonly WindowsPdfPages _pages;
    private bool _disposed;

    public InfoPanelNativePreviewKind Kind => InfoPanelNativePreviewKind.WindowsPdf;
    public InfoPanelNativePreviewRequest Request { get; }
    public Node ViewNode => _pages;
    public PreviewOutcome? InitialOutcome => null;
    public event Action<PreviewOutcome>? OutcomeChanged;

    internal WindowsPdfPages PagesComponent => _pages;

    public WindowsPdfNativePreviewHandle(
        InfoPanelNativePreviewRequest request,
        IWindowsPdfSessionFactory? sessionFactoryOverride = null,
        Action<Action>? uiDispatcher = null)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        var instanceId = Interlocked.Increment(ref s_nextInstanceId);
        _pages = sessionFactoryOverride != null
            ? new WindowsPdfPages(request.FilePath, sessionFactoryOverride, uiDispatcher)
            : new WindowsPdfPages(request.FilePath);
        _pages.Key = $"info-win-pdf:{instanceId}";
        _pages.OnLoadResult = OnLoadResult;
    }

    private void OnLoadResult(int result)
    {
        if (_disposed) return;
        if (result == 1)
            OutcomeChanged?.Invoke(PreviewOutcome.Ready);
        else if (result == 2)
            OutcomeChanged?.Invoke(PreviewOutcome.Terminal("ui.preview-pdf-locked", "此 PDF 已加密，请解锁后预览"));
        else
            OutcomeChanged?.Invoke(PreviewOutcome.Failed("preview.unavailable", "无法打开 PDF 文件", canRetry: false));
    }

    public void SetOccluded(bool occluded)
    {
        // WindowsPdfPages renders pure AwAUI bitmaps without a native HWND airspace.
    }

    public void UpdateAppearance(bool isDark, double cornerRadius)
    {
    }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
        if (!_disposed && widthDip > 1.0 && heightDip > 1.0)
            _pages.UpdateViewport(widthDip, heightDip, renderScaling);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OutcomeChanged = null;
        _pages.OnLoadResult = null;
        _pages.Dispose();
    }
}

internal sealed class MacDocumentNativePreviewHandle : IInfoPanelNativePreviewHandle
{
    private static long s_nextInstanceId;
    private readonly AwDocumentPreviewHost _host;
    private bool _disposed;

    public InfoPanelNativePreviewKind Kind { get; }
    public InfoPanelNativePreviewRequest Request { get; }
    public Node ViewNode => _host;
    public PreviewOutcome? InitialOutcome => null;
    public event Action<PreviewOutcome>? OutcomeChanged;

    internal AwDocumentPreviewHost HostComponent => _host;

    public MacDocumentNativePreviewHandle(
        InfoPanelNativePreviewRequest request,
        IMacDocumentPreviewNativeAdapter? nativeAdapterOverride = null,
        Func<IntPtr>? ownerNativeViewProvider = null,
        Func<bool>? isUiThread = null,
        Action<Action>? uiDispatcher = null)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        var isPdf = request.Kind == InfoPanelNativePreviewKind.MacPdf;
        Kind = isPdf ? InfoPanelNativePreviewKind.MacPdf : InfoPanelNativePreviewKind.MacDocument;
        var instanceId = Interlocked.Increment(ref s_nextInstanceId);
        _host = nativeAdapterOverride != null
            || ownerNativeViewProvider != null
            || isUiThread != null
            || uiDispatcher != null
            ? new AwDocumentPreviewHost(
                request.FilePath,
                isPdf: isPdf,
                onKey: null,
                nativeAdapter: nativeAdapterOverride,
                ownerNativeViewProvider: ownerNativeViewProvider,
                isUiThread: isUiThread,
                uiDispatcher: uiDispatcher)
            : new AwDocumentPreviewHost(request.FilePath, isPdf: isPdf, onKey: null);
        _host.FitPanelHeight = true;
        _host.Key = $"info-mac-doc:{instanceId}";
        _host.NavigationKeys = request.NavigationKeysEnabled;
        _host.IsOccluded = request.IsOccluded;
        _host.SquareCorners = false;
        _host.CornerRadius = request.CornerRadius;
        _host.OnLoadResult = OnLoadResult;
    }

    private void OnLoadResult(int result)
    {
        if (_disposed) return;
        if (result == 1)
            OutcomeChanged?.Invoke(PreviewOutcome.Ready);
        else if (result == 2)
            OutcomeChanged?.Invoke(PreviewOutcome.Terminal("ui.preview-pdf-locked", "此 PDF 已加密，请解锁后预览"));
        else
            OutcomeChanged?.Invoke(PreviewOutcome.Failed("preview.unavailable", "无法读取或预览此文档", canRetry: false));
    }

    public void SetOccluded(bool occluded)
    {
        if (!_disposed)
            _host.SetOccluded(occluded);
    }

    public void UpdateAppearance(bool isDark, double cornerRadius)
    {
        if (!_disposed)
            _host.RefreshAppearance();
    }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OutcomeChanged = null;
        _host.OnLoadResult = null;
        _host.Dispose();
    }
}

internal sealed class MacVideoNativePreviewHandle : IInfoPanelNativePreviewHandle
{
    private static long s_nextInstanceId;
    private readonly AwVideoPreviewHost _host;
    private bool _disposed;

    public InfoPanelNativePreviewKind Kind => InfoPanelNativePreviewKind.MacVideo;
    public InfoPanelNativePreviewRequest Request { get; }
    public Node ViewNode => _host;
    public PreviewOutcome? InitialOutcome => null;
    public event Action<PreviewOutcome>? OutcomeChanged;

    internal AwVideoPreviewHost HostComponent => _host;

    public MacVideoNativePreviewHandle(InfoPanelNativePreviewRequest request)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        var instanceId = Interlocked.Increment(ref s_nextInstanceId);
        _host = new AwVideoPreviewHost(request.FilePath, onKey: null, onLoaded: OnVideoLoaded)
        {
            FitPanelHeight = true,
            Key = $"info-mac-video:{instanceId}",
            SquareCorners = false,
            CornerRadius = request.CornerRadius,
            AutoPlay = false,
            Active = !request.IsOccluded
        };
    }

    private void OnVideoLoaded(bool loaded)
    {
        if (_disposed) return;
        if (loaded)
            OutcomeChanged?.Invoke(PreviewOutcome.Ready);
        else
            OutcomeChanged?.Invoke(PreviewOutcome.Failed("ui.preview-video-unplayable", "无法播放此视频", canRetry: false));
    }

    public void SetOccluded(bool occluded)
    {
        if (!_disposed)
            _host.Active = !occluded;
    }

    public void UpdateAppearance(bool isDark, double cornerRadius)
    {
        if (!_disposed)
            _host.RefreshAppearance();
    }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        OutcomeChanged = null;
        _host.Active = false;
        _host.Dispose();
    }
}
