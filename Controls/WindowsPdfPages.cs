using System;
using System.Globalization;
using System.Threading;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;

namespace MacExplorer.AwAUI.Controls;

internal readonly record struct WindowsPdfScrollMetrics(
    double ViewportWidth,
    double ViewportHeight,
    double ContentHeight,
    double OffsetY,
    bool IsLayoutReady);

internal interface IWindowsPdfScrollTarget
{
    bool TryGetMetrics(out WindowsPdfScrollMetrics metrics);
    bool TryScrollToY(double offsetY);
}

/// <summary>
/// Continuous scrollable Windows PDF preview component backed by WinRT Windows.Data.Pdf
/// via <see cref="WindowsPdfPreviewController"/> and <see cref="PdfContinuousLayout"/>.
/// Renders centered rounded white page cards with lazy visible-range decoding, 1-page edge
/// prefetch, bounded memory eviction, single-threaded session ownership, programmatic page
/// navigation via <see cref="ScrollController"/>, and explicit password-protected / failure states.
/// Note: Windows.Data.Pdf renders raster page bitmaps and does not expose native text selection
/// or keyword highlighting APIs.
/// </summary>
public sealed class WindowsPdfPages : global::AwAUI.UI.Component, IDisposable
{
    private const double DefaultFallbackViewportWidth =
        PdfContinuousLayout.MaxPageWidth + PdfContinuousLayout.HorizontalPageMargin * 2;
    private const int ScrollObserveIntervalMs = 100;

    private readonly string _path;
    private readonly IWindowsPdfSessionFactory? _sessionFactoryOverride;
    private readonly Action<Action>? _uiDispatcherOverride;
    private readonly int? _maxMemoryPagesOverride;
    private readonly long? _maxMemoryBytesOverride;
    private readonly int? _maxPreviewPagesOverride;

    private readonly Ref<Element> _viewportRef = new();
    private readonly Ref<Element> _contentRef = new();
    private readonly ScrollController _scrollController = new()
    {
        ScrollbarWidth = ScrollbarWidth.None
    };
    private readonly IWindowsPdfScrollTarget _scrollTarget;

    private WindowsPdfPreviewController? _controller;
    private Task _workerCompletion = Task.CompletedTask;
    private Timer? _scrollObserverTimer;
    private Action<ScrollEvent>? _scrollHandler;
    private int _viewportSyncQueued;
    private int? _pendingNavigatePage;
    private int? _stickyNavigatePage;
    private bool _hasPendingScrollApply;
    private int _pendingNavigateGeneration;
    private bool _isApplyingProgrammaticScroll;
    private bool _isHandlingNavigation;
    private double _lastProgrammaticOffsetY = -1;
    private double _lastSampledWidth;
    private double _lastSampledHeight;
    private double _lastSampledOffsetY = -1;
    private bool _disposed;

    public WindowsPdfPages(string path)
    {
        _path = path ?? string.Empty;
        _scrollTarget = new DomScrollTarget(this);
    }

    internal WindowsPdfPages(
        string path,
        IWindowsPdfSessionFactory sessionFactory,
        Action<Action>? uiDispatcher = null,
        int? maxMemoryPages = null,
        long? maxMemoryBytes = null,
        int? maxPreviewPages = null,
        IWindowsPdfScrollTarget? scrollTarget = null)
    {
        _path = path ?? string.Empty;
        _sessionFactoryOverride = sessionFactory;
        _uiDispatcherOverride = uiDispatcher;
        _maxMemoryPagesOverride = maxMemoryPages;
        _maxMemoryBytesOverride = maxMemoryBytes;
        _maxPreviewPagesOverride = maxPreviewPages;
        _scrollTarget = scrollTarget ?? new DomScrollTarget(this);
    }

    public string FilePath => _path;

    /// <summary>
    /// Optional load result callback matching AwDocumentPreviewHost / SuperPreviewView conventions:
    /// 1 = ready, 2 = password protected, 0 = failed / unavailable.
    /// </summary>
    public Action<int>? OnLoadResult { get; set; }

    /// <summary>Optional display scaling override (defaults to active main window RenderScaling).</summary>
    public double? RenderScaling { get; set; }

    internal WindowsPdfPreviewController? ControllerForTest => _controller;
    internal Task WorkerCompletionForTest => _workerCompletion;
    internal ScrollController ScrollControllerForTest => _scrollController;
    internal int? PendingNavigatePageForTest => _hasPendingScrollApply ? _pendingNavigatePage : null;
    internal int? StickyNavigatePageForTest => _stickyNavigatePage;
    internal double LastAppliedScrollOffsetYForTest => _lastProgrammaticOffsetY;

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
        if (_disposed) return;
        if (double.IsFinite(renderScaling) && renderScaling > 0)
            RenderScaling = renderScaling;
        if (double.IsFinite(widthDip) && widthDip > 0 && double.IsFinite(heightDip) && heightDip > 0)
        {
            _lastSampledWidth = widthDip;
            _lastSampledHeight = heightDip;
        }
        var controller = _controller;
        if (controller == null) return;
        if (_hasPendingScrollApply && TryApplyPendingNavigation(controller))
            return;
        var offsetY = _hasPendingScrollApply && _pendingNavigatePage is { } pending
            ? ComputePageScrollOffset(controller, widthDip, pending)
            : Math.Max(0, _lastSampledOffsetY);
        controller.UpdateViewport(widthDip, heightDip, offsetY, ResolveRenderScaling());
    }

    /// <summary>
    /// Navigates to the specified 1-based page by prioritizing page rendering/aspect probing and
    /// scrolling the continuous page stack to the corresponding <see cref="PdfContinuousLayout"/> offset
    /// once the document is ready and viewport layout is available.
    /// Note: <paramref name="query"/> is accepted for cross-platform parity; Windows.Data.Pdf does not
    /// provide native keyword highlighting on rendered page bitmaps.
    /// </summary>
    public void NavigateTo(int page, string? query = null)
    {
        if (_disposed) return;

        var normalizedPage = Math.Max(1, page);
        _pendingNavigatePage = normalizedPage;
        _stickyNavigatePage = null;
        _hasPendingScrollApply = true;
        var generation = ++_pendingNavigateGeneration;

        var controller = _controller;
        if (controller != null && controller.State == WindowsPdfLoadState.Ready && controller.PageCount > 0)
        {
            var clampedPage = Math.Clamp(normalizedPage, 1, controller.PageCount);
            _pendingNavigatePage = clampedPage;
            bool applied;
            _isHandlingNavigation = true;
            try
            {
                controller.PrioritizePage(clampedPage);
                applied = TryApplyPendingNavigation(controller);
            }
            finally
            {
                _isHandlingNavigation = false;
            }

            if (!applied)
            {
                PostToUi(() =>
                {
                    if (_disposed || generation != _pendingNavigateGeneration)
                        return;
                    SyncViewportFromDom();
                });
            }
        }

        if (IsMounted) Invalidate();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is WindowsPdfPages next && string.Equals(_path, next._path, StringComparison.Ordinal);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is WindowsPdfPages next
           && string.Equals(_path, next._path, StringComparison.Ordinal)
           && RenderScaling == next.RenderScaling;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not WindowsPdfPages next) return;
        OnLoadResult = next.OnLoadResult;
        if (RenderScaling != next.RenderScaling)
        {
            RenderScaling = next.RenderScaling;
            if (_lastSampledWidth > 0 && _lastSampledHeight > 0 && _controller != null)
            {
                var offsetY = _hasPendingScrollApply && _pendingNavigatePage is { } pending
                    ? ComputePageScrollOffset(_controller, _lastSampledWidth, pending)
                    : Math.Max(0, _lastSampledOffsetY);
                _controller.UpdateViewport(_lastSampledWidth, _lastSampledHeight, offsetY, ResolveRenderScaling());
            }
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        if (_scrollHandler == null)
        {
            _scrollHandler = _ => OnScrollControllerScrolled();
            _scrollController.Scrolled += _scrollHandler;
        }
        EnsureControllerStarted();
        StartScrollObserver();
        PostToUi(SyncViewportFromDom);
    }

    protected override void OnUnmount()
    {
        Dispose();
        base.OnUnmount();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pendingNavigateGeneration++;
        _hasPendingScrollApply = false;
        _pendingNavigatePage = null;
        _stickyNavigatePage = null;
        StopScrollObserver();
        if (_scrollHandler != null)
        {
            _scrollController.Scrolled -= _scrollHandler;
            _scrollHandler = null;
        }
        if (_controller != null)
        {
            _controller.StateChanged -= OnControllerStateChanged;
            _controller.LoadResultReported -= OnControllerLoadResult;
            _controller.Dispose();
            _controller = null;
        }
    }

    internal void MountForTest() => OnMount();
    internal void UnmountForTest() => OnUnmount();
    internal Node BuildForTest() => Build();
    internal void SyncViewportFromDomForTest() => SyncViewportFromDom();

    internal Div? BuildPageStackForTest()
    {
        var controller = _controller;
        if (controller == null || controller.State != WindowsPdfLoadState.Ready || controller.PageCount == 0)
            return null;
        return BuildPageStack(controller);
    }

    protected override Node Build()
    {
        var controller = _controller;
        var state = controller?.State ?? WindowsPdfLoadState.Loading;

        if (state == WindowsPdfLoadState.Loading)
        {
            return BuildStatusView(
                "loading",
                AppIcons.FilePdf,
                LocalizationText.Get("preview.loading"),
                subtitle: null,
                isError: false);
        }

        if (state == WindowsPdfLoadState.PasswordProtected)
        {
            return BuildStatusView(
                "password-protected",
                AppIcons.FilePdf,
                LocalizationText.Get("此 PDF 已加密，请解锁后预览"),
                subtitle: LocalizationText.Get("受密码保护的 PDF 文档无法直接预览"),
                isError: false);
        }

        if (state == WindowsPdfLoadState.UnsupportedPlatform)
        {
            return BuildStatusView(
                "unsupported",
                AppIcons.FilePdf,
                LocalizationText.Get("preview.unavailable"),
                subtitle: LocalizationText.Get("当前平台不支持 Windows PDF 连续预览"),
                isError: true);
        }

        if (state == WindowsPdfLoadState.Failed || controller == null || controller.PageCount == 0)
        {
            return BuildStatusView(
                "failed",
                AppIcons.FilePdf,
                LocalizationText.Get("无法打开 PDF 文件"),
                subtitle: LocalizationText.Get("preview.unavailable"),
                isError: true);
        }

        var content = BuildPageStack(controller);

        var scrollDiv = new Div
        {
            Key = "win-pdf-scroll-inner",
            Ref = _viewportRef,
            Style = "flex:1;min-height:0;width:100%;height:100%;overflow-y:auto;overflow-x:hidden;background:var(--surface-muted);display:flex;flex-direction:column;",
            Children = { content }
        };

        var root = new Div
        {
            Key = "win-pdf-root",
            Style = "position:relative;flex:1;min-height:0;width:100%;height:100%;display:flex;flex-direction:column;overflow:hidden;background:var(--surface-muted);",
            Children =
            {
                AppScrollArea.Wrap(scrollDiv, controller: _scrollController, key: "win-pdf-scroll"),
                new DrawingSurface
                {
                    Key = "win-pdf-viewport-probe",
                    Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;",
                    PaintVersion = 0,
                    Draw = _ => ScheduleViewportSync()
                }
            }
        };

        return root;
    }

    private Div BuildPageStack(WindowsPdfPreviewController controller)
    {
        var effectiveViewportWidth = controller.ViewportWidth > 0
            ? controller.ViewportWidth
            : DefaultFallbackViewportWidth;
        var pageWidth = PdfContinuousLayout.PageWidth(effectiveViewportWidth);
        var window = controller.ComputeMaterializedWindow(effectiveViewportWidth);

        var content = new Div
        {
            Key = "win-pdf-content",
            Ref = _contentRef,
            Style = FormattableString.Invariant(
                $"position:relative;width:100%;display:flex;flex-direction:column;align-items:center;padding:{PdfContinuousLayout.VerticalInset:0.##}px 0 {PdfContinuousLayout.VerticalInset:0.##}px 0;box-sizing:border-box;")
        };

        if (window.TopSpacerHeight > 0.5)
        {
            content.Children.Add(new Div
            {
                Key = "win-pdf-top-spacer",
                Style = FormattableString.Invariant(
                    $"width:1px;height:{window.TopSpacerHeight:0.##}px;flex-shrink:0;pointer-events:none;")
            });
        }

        var pages = controller.Pages;
        for (var i = window.First; i < window.LastExclusive; i++)
            content.Children.Add(BuildPageCard(pages[i], pageWidth));

        if (window.BottomSpacerHeight > 0.5)
        {
            content.Children.Add(new Div
            {
                Key = "win-pdf-bottom-spacer",
                Style = FormattableString.Invariant(
                    $"width:1px;height:{window.BottomSpacerHeight:0.##}px;flex-shrink:0;pointer-events:none;")
            });
        }

        return content;
    }

    private Node BuildPageCard(WindowsPdfPageSlot slot, double pageWidth)
    {
        var pageHeight = pageWidth * PdfContinuousLayout.NormalizeAspectRatio(slot.AspectRatio);
        var radius = PdfContinuousLayout.PageCornerRadius;
        var marginX = PdfContinuousLayout.HorizontalPageMargin;
        var gapY = PdfContinuousLayout.VerticalPageGap;

        var card = new Div
        {
            Key = $"win-pdf-page-{slot.Index}",
            Class = "win-pdf-page-card",
            Style = FormattableString.Invariant(
                $"width:{pageWidth:0.##}px;max-width:{PdfContinuousLayout.MaxPageWidth:0.##}px;height:{pageHeight:0.##}px;margin:0 {marginX:0.##}px {gapY:0.##}px {marginX:0.##}px;border-radius:{radius:0.##}px;background:#FFFFFF;box-shadow:var(--shadow-card);overflow:hidden;flex-shrink:0;display:flex;align-items:center;justify-content:center;position:relative;")
        };
        card.Attributes["data-page-index"] = slot.Index.ToString(CultureInfo.InvariantCulture);

        if (slot.ImageSource is { } source)
        {
            card.Children.Add(new Image
            {
                Key = $"win-pdf-img-{slot.Index}",
                Source = source,
                Style = FormattableString.Invariant(
                    $"width:100%;height:100%;display:block;object-fit:contain;border-radius:{radius:0.##}px;")
            });
        }
        else if (slot.Failed)
        {
            card.Attributes["data-page-failed"] = "true";
            var pageIndex = slot.Index;
            card.Children.Add(new Div
            {
                Class = "win-pdf-page-error",
                Style = "display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;padding:16px;",
                Children =
                {
                    new Span(LocalizationText.Get($"第 {pageIndex + 1} 页渲染失败"))
                    {
                        Style = "font-size:12px;color:var(--danger);text-align:center;"
                    },
                    GlobalControls.Button(
                        LocalizationText.Get("ui.093"),
                        () => _controller?.RetryPage(pageIndex),
                        "secondary",
                        compact: true)
                }
            });
        }

        return card;
    }

    private static Div BuildStatusView(string statusKey, string iconPath, string title, string? subtitle, bool isError)
    {
        var wrap = new Div
        {
            Class = "win-pdf-status",
            Style = "flex:1;min-height:0;width:100%;height:100%;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;padding:24px;background:var(--surface-muted);box-sizing:border-box;"
        };
        wrap.Attributes["data-status"] = statusKey;
        wrap.Attributes["aria-label"] = title;
        wrap.Children.Add(FluentIcon.Create(iconPath, 34, isError ? "var(--danger)" : "var(--text-muted)"));
        wrap.Children.Add(new Span(title)
        {
            Style = $"font-size:13.5px;font-weight:600;color:{(isError ? "var(--danger)" : "var(--text-primary)")};text-align:center;max-width:420px;"
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            wrap.Children.Add(new Span(subtitle)
            {
                Style = "font-size:12px;color:var(--text-muted);text-align:center;max-width:420px;"
            });
        }
        return wrap;
    }

    private void EnsureControllerStarted()
    {
        if (_disposed || _controller != null) return;
        _controller = new WindowsPdfPreviewController(
            _path,
            _sessionFactoryOverride,
            PostToUi,
            _maxPreviewPagesOverride,
            _maxMemoryPagesOverride,
            _maxMemoryBytesOverride);
        _controller.StateChanged += OnControllerStateChanged;
        _controller.LoadResultReported += OnControllerLoadResult;
        _controller.Start();
        _workerCompletion = _controller.WorkerCompletion;
    }

    private void OnControllerStateChanged()
    {
        if (_disposed || _isHandlingNavigation) return;
        var controller = _controller;
        if (controller != null && controller.State == WindowsPdfLoadState.Ready && controller.PageCount > 0)
        {
            if (_hasPendingScrollApply && _pendingNavigatePage is { } pendingPage)
            {
                var clampedPage = Math.Clamp(pendingPage, 1, controller.PageCount);
                _pendingNavigatePage = clampedPage;
                bool applied;
                _isHandlingNavigation = true;
                try
                {
                    controller.PrioritizePage(clampedPage);
                    applied = TryApplyPendingNavigation(controller);
                }
                finally
                {
                    _isHandlingNavigation = false;
                }

                if (!applied)
                {
                    var generation = _pendingNavigateGeneration;
                    PostToUi(() =>
                    {
                        if (_disposed || generation != _pendingNavigateGeneration)
                            return;
                        SyncViewportFromDom();
                    });
                }
            }
            else if (_stickyNavigatePage is { } stickyPage)
            {
                _isHandlingNavigation = true;
                try
                {
                    TryRealignStickyNavigation(controller, stickyPage);
                }
                finally
                {
                    _isHandlingNavigation = false;
                }
            }
            else if (_lastSampledWidth <= 0)
            {
                PostToUi(SyncViewportFromDom);
            }
        }
        else if (controller != null
                 && controller.State is WindowsPdfLoadState.Failed
                     or WindowsPdfLoadState.PasswordProtected
                     or WindowsPdfLoadState.UnsupportedPlatform)
        {
            _hasPendingScrollApply = false;
            _pendingNavigatePage = null;
            _stickyNavigatePage = null;
        }

        if (IsMounted) Invalidate();
    }

    private void OnControllerLoadResult(int code)
    {
        if (_disposed) return;
        OnLoadResult?.Invoke(code);
    }

    private void OnScrollControllerScrolled()
    {
        if (_disposed || _isApplyingProgrammaticScroll)
            return;
        if (_stickyNavigatePage.HasValue
            && _lastProgrammaticOffsetY >= 0
            && Math.Abs((double)_scrollController.OffsetY - _lastProgrammaticOffsetY) > 2.0)
        {
            _stickyNavigatePage = null;
        }
        ScheduleViewportSync();
    }

    private void StartScrollObserver()
    {
        if (_uiDispatcherOverride != null || _scrollObserverTimer != null || _disposed)
            return;
        _scrollObserverTimer = new Timer(
            _ => ScheduleViewportSync(),
            null,
            ScrollObserveIntervalMs,
            ScrollObserveIntervalMs);
    }

    private void StopScrollObserver()
    {
        var timer = Interlocked.Exchange(ref _scrollObserverTimer, null);
        timer?.Dispose();
    }

    private void ScheduleViewportSync()
    {
        if (_disposed) return;
        if (Interlocked.Exchange(ref _viewportSyncQueued, 1) != 0)
            return;
        PostToUi(() =>
        {
            Interlocked.Exchange(ref _viewportSyncQueued, 0);
            SyncViewportFromDom();
        });
    }

    private void SyncViewportFromDom()
    {
        if (_disposed || _controller == null || _controller.State != WindowsPdfLoadState.Ready)
            return;

        if (_hasPendingScrollApply && TryApplyPendingNavigation(_controller))
            return;

        if (!_scrollTarget.TryGetMetrics(out var metrics)
            || metrics.ViewportWidth <= 1
            || metrics.ViewportHeight <= 1)
        {
            return;
        }

        var width = metrics.ViewportWidth;
        var height = metrics.ViewportHeight;
        var offsetY = Math.Max(0.0, metrics.OffsetY);

        if (_hasPendingScrollApply && _pendingNavigatePage is { } pendingPage)
        {
            var targetOffset = ComputePageScrollOffset(_controller, width, pendingPage);
            if (Math.Abs(width - _lastSampledWidth) >= 0.5
                || Math.Abs(height - _lastSampledHeight) >= 0.5
                || Math.Abs(targetOffset - _controller.OffsetY) >= 0.5)
            {
                _lastSampledWidth = width;
                _lastSampledHeight = height;
                _controller.UpdateViewport(width, height, targetOffset, ResolveRenderScaling());
                if (IsMounted) Invalidate();
            }
            return;
        }

        if (_stickyNavigatePage.HasValue
            && _lastProgrammaticOffsetY >= 0
            && Math.Abs(offsetY - _lastProgrammaticOffsetY) > 2.0)
        {
            _stickyNavigatePage = null;
        }

        if (Math.Abs(width - _lastSampledWidth) < 0.5
            && Math.Abs(height - _lastSampledHeight) < 0.5
            && Math.Abs(offsetY - _lastSampledOffsetY) < 0.5)
        {
            return;
        }

        _lastSampledWidth = width;
        _lastSampledHeight = height;
        _lastSampledOffsetY = offsetY;

        _controller.UpdateViewport(width, height, offsetY, ResolveRenderScaling());
        if (IsMounted) Invalidate();
    }

    private bool TryApplyPendingNavigation(WindowsPdfPreviewController controller)
    {
        if (_disposed || !_hasPendingScrollApply || _pendingNavigatePage is not { } requestedPage)
            return false;
        if (controller.State != WindowsPdfLoadState.Ready || controller.PageCount <= 0)
            return false;

        if (!_scrollTarget.TryGetMetrics(out var metrics)
            || !metrics.IsLayoutReady
            || metrics.ViewportWidth <= 1
            || metrics.ViewportHeight <= 1)
        {
            if (_lastSampledWidth > 1 && _lastSampledHeight > 1)
            {
                var previewOffset = ComputePageScrollOffset(controller, _lastSampledWidth, requestedPage);
                controller.UpdateViewport(_lastSampledWidth, _lastSampledHeight, previewOffset, ResolveRenderScaling());
            }
            return false;
        }

        var targetPage = Math.Clamp(requestedPage, 1, controller.PageCount);
        var rawTargetY = ComputePageScrollOffset(controller, metrics.ViewportWidth, targetPage);
        var totalLayoutHeight = ComputeTotalLayoutHeight(controller, metrics.ViewportWidth);
        var maxScrollY = Math.Max(0.0, metrics.ContentHeight - metrics.ViewportHeight);

        if (targetPage > 1 && totalLayoutHeight > metrics.ViewportHeight + 1.0 && maxScrollY <= 0.5)
        {
            _lastSampledWidth = metrics.ViewportWidth;
            _lastSampledHeight = metrics.ViewportHeight;
            controller.UpdateViewport(metrics.ViewportWidth, metrics.ViewportHeight, rawTargetY, ResolveRenderScaling());
            return false;
        }

        var clampedTargetY = targetPage <= 1
            ? 0.0
            : Math.Clamp(rawTargetY, 0.0, maxScrollY);

        if (!ApplyProgrammaticScroll(clampedTargetY))
            return false;

        _hasPendingScrollApply = false;
        _pendingNavigatePage = null;
        _stickyNavigatePage = targetPage;
        _lastSampledWidth = metrics.ViewportWidth;
        _lastSampledHeight = metrics.ViewportHeight;
        _lastSampledOffsetY = clampedTargetY;

        controller.UpdateViewport(metrics.ViewportWidth, metrics.ViewportHeight, clampedTargetY, ResolveRenderScaling());
        if (IsMounted) Invalidate();
        return true;
    }

    private void TryRealignStickyNavigation(WindowsPdfPreviewController controller, int stickyPage)
    {
        if (_disposed || controller.State != WindowsPdfLoadState.Ready || controller.PageCount <= 0)
            return;
        if (!_scrollTarget.TryGetMetrics(out var metrics)
            || !metrics.IsLayoutReady
            || metrics.ViewportWidth <= 1
            || metrics.ViewportHeight <= 1)
        {
            return;
        }

        if (_lastProgrammaticOffsetY >= 0 && Math.Abs(metrics.OffsetY - _lastProgrammaticOffsetY) > 2.0)
        {
            _stickyNavigatePage = null;
            return;
        }

        var targetPage = Math.Clamp(stickyPage, 1, controller.PageCount);
        var rawTargetY = ComputePageScrollOffset(controller, metrics.ViewportWidth, targetPage);
        var maxScrollY = Math.Max(0.0, metrics.ContentHeight - metrics.ViewportHeight);
        var clampedTargetY = targetPage <= 1 ? 0.0 : Math.Clamp(rawTargetY, 0.0, maxScrollY);

        if (Math.Abs(clampedTargetY - _lastSampledOffsetY) < 1.0)
            return;

        if (!ApplyProgrammaticScroll(clampedTargetY))
            return;

        _lastSampledWidth = metrics.ViewportWidth;
        _lastSampledHeight = metrics.ViewportHeight;
        _lastSampledOffsetY = clampedTargetY;
        controller.UpdateViewport(metrics.ViewportWidth, metrics.ViewportHeight, clampedTargetY, ResolveRenderScaling());
    }

    private bool ApplyProgrammaticScroll(double targetY)
    {
        var clamped = Math.Max(0.0, targetY);
        _isApplyingProgrammaticScroll = true;
        try
        {
            if (!_scrollTarget.TryScrollToY(clamped))
                return false;
            _lastProgrammaticOffsetY = clamped;
            return true;
        }
        finally
        {
            _isApplyingProgrammaticScroll = false;
        }
    }

    internal static double ComputePageScrollOffset(WindowsPdfPreviewController controller, double viewportWidth, int pageNumberOneBased)
    {
        if (controller.PageCount <= 0 || pageNumberOneBased <= 1)
            return 0.0;
        var index = Math.Clamp(pageNumberOneBased - 1, 0, controller.PageCount - 1);
        var effectiveWidth = viewportWidth > 0 ? viewportWidth : DefaultFallbackViewportWidth;
        return Math.Max(0.0, PdfContinuousLayout.PageTop(controller.AspectRatios, effectiveWidth, index) - PdfContinuousLayout.VerticalInset);
    }

    private static double ComputeTotalLayoutHeight(WindowsPdfPreviewController controller, double viewportWidth)
    {
        if (controller.PageCount <= 0)
            return 0.0;
        var effectiveWidth = viewportWidth > 0 ? viewportWidth : DefaultFallbackViewportWidth;
        return Math.Max(0.0, PdfContinuousLayout.PageTop(controller.AspectRatios, effectiveWidth, controller.PageCount) - PdfContinuousLayout.VerticalInset);
    }

    private sealed class DomScrollTarget(WindowsPdfPages owner) : IWindowsPdfScrollTarget
    {
        public bool TryGetMetrics(out WindowsPdfScrollMetrics metrics)
        {
            metrics = default;
            var viewportEl = owner._viewportRef.Current;
            var contentEl = owner._contentRef.Current;
            if (viewportEl == null || contentEl == null)
                return false;

            var vpRect = viewportEl.GetBoundingClientRect();
            if (vpRect.Width <= 1f || vpRect.Height <= 1f)
                return false;

            var contentRect = contentEl.GetBoundingClientRect();
            var sc = owner._scrollController;
            var width = (double)vpRect.Width;
            var height = (double)vpRect.Height;
            var scContentHeight = Math.Max((double)sc.ContentSize.Height, (double)sc.ViewportSize.Height + (double)sc.MaxOffset.Y);
            var contentHeight = Math.Max((double)contentRect.Height, scContentHeight);
            var offsetY = sc.MaxOffset.Y > 0 || sc.OffsetY > 0
                ? Math.Max(0.0, (double)sc.OffsetY)
                : Math.Max(0.0, (double)(vpRect.Y - contentRect.Y));

            metrics = new WindowsPdfScrollMetrics(
                ViewportWidth: width,
                ViewportHeight: height,
                ContentHeight: contentHeight,
                OffsetY: offsetY,
                IsLayoutReady: contentHeight > 1.0);
            return true;
        }

        public bool TryScrollToY(double offsetY)
        {
            if (owner._viewportRef.Current == null)
                return false;
            var sc = owner._scrollController;
            var target = Math.Max(0.0, offsetY);
            if (sc.MaxOffset.Y > 0)
                target = Math.Min(target, (double)sc.MaxOffset.Y);
            sc.JumpTo(0f, (float)target);
            return true;
        }
    }

    private void PostToUi(Action action)
    {
        if (_disposed) return;
        if (_uiDispatcherOverride != null)
        {
            _uiDispatcherOverride(action);
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                action();
        });
    }

    private double ResolveRenderScaling()
    {
        if (RenderScaling is { } explicitScale && double.IsFinite(explicitScale) && explicitScale > 0)
            return explicitScale;
        try
        {
            var s = App.DesktopLifetime.MainWindow?.RenderScaling ?? 1.0;
            return double.IsFinite(s) && s > 0 ? s : 1.0;
        }
        catch
        {
            return 1.0;
        }
    }
}
