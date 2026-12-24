using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Assets;
using Icons = MacExplorer.Assets.Icons;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Preview;

/// <summary>
/// Pure Avalonia host-owned paged preview control for stateless WASM preview plugins.
/// All chrome, paging controls, zoom/rotate controls, error banner, and theme colors belong
/// to the host via DynamicResource brushes; toggling light/dark mode never calls the plugin
/// or invalidates cached pages.
/// </summary>
internal sealed class PluginPagedPreviewView : UserControl, IDisposable
{
    private readonly PreviewPluginProvider _provider;
    private readonly PreviewPluginWorkerPool _pool;
    private readonly PreviewDiskCache _diskCache;
    private readonly FileSystemEntry _entry;
    private readonly string _resolvedPath;
    private readonly long _fileSize;
    private readonly long _lastWriteUtcTicks;
    private readonly string _sessionId;
    private readonly PreviewHostPageCache _memoryCache;
    private readonly PluginPreviewOpenResult _openResult;
    private readonly bool _compact;

    private readonly Image _pageImage;
    private readonly ScrollViewer _imageScroll;
    private readonly TextBlock _pageLabel;
    private readonly AppButton _prevBtn;
    private readonly AppButton _nextBtn;
    private readonly AppButton _zoomOutBtn;
    private readonly AppButton _zoomResetBtn;
    private readonly AppButton _zoomInBtn;
    private readonly AppButton _rotateBtn;
    private readonly Border _loadingOverlay;
    private readonly Border _errorOverlay;
    private readonly TextBlock _errorText;
    private readonly AppButton _retryBtn;
    private readonly RotateTransform _rotateTransform = new(0);

    private int _currentPageIndex;
    private int _rotationDegrees;
    private double _zoomFactor = 1.0;
    private long _renderSeq;
    private int _lastQuantizedW;
    private int _lastQuantizedH;
    private CancellationTokenSource? _resizeDebounceCts;
    private bool _renderInFlight;
    private (int PageIndex, int W, int H)? _pendingRender;
    private bool _disposed;

    internal int RenderCallCount { get; private set; }
    internal int ThemeChangedCount { get; private set; }
    internal int CurrentPageIndex => _currentPageIndex;
    internal int PageCount => Math.Max(1, _openResult.PageCount);

    public PluginPagedPreviewView(
        PreviewPluginProvider provider,
        PreviewPluginWorkerPool pool,
        PreviewDiskCache diskCache,
        FileSystemEntry entry,
        string resolvedPath,
        long fileSize,
        long lastWriteUtcTicks,
        string sessionId,
        PluginPreviewOpenResult openResult,
        PreviewSessionCoordinator coordinator,
        bool compact = false)
    {
        _provider = provider;
        _pool = pool;
        _diskCache = diskCache;
        _entry = entry;
        _resolvedPath = resolvedPath;
        _fileSize = fileSize;
        _lastWriteUtcTicks = lastWriteUtcTicks;
        _sessionId = sessionId;
        _openResult = openResult;
        _compact = compact;
        _memoryCache = new PreviewHostPageCache(coordinator.TrackBitmapBytes);

        _pageImage = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = _rotateTransform
        };
        RenderOptions.SetBitmapInterpolationMode(_pageImage, BitmapInterpolationMode.HighQuality);

        _imageScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = _pageImage
        };

        _loadingOverlay = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(12, 6),
            CornerRadius = new CornerRadius(8),
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceElevatedBrush"),
            [!Border.BoxShadowProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ControlSurfaceShadow"),
            Child = new TextBlock
            {
                Text = LocalizationText.Get("preview.loading"),
                [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextMutedBrush")
            }
        };

        _errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 320,
            TextAlignment = TextAlignment.Center,
            [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextSecondaryBrush")
        };
        _retryBtn = new AppButton
        {
            Content = LocalizationText.Get("ui.093"),
            Classes = { "secondary", "compact" },
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _retryBtn.Click += (_, _) => QueueRenderCurrentPage(force: true);

        _errorOverlay = new Border
        {
            IsVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(16),
            CornerRadius = new CornerRadius(12),
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceElevatedBrush"),
            [!Border.BoxShadowProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ControlSurfaceShadow"),
            Child = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { _errorText, _retryBtn }
            }
        };

        var prevIcon = new PathIcon
        {
            Data = Geometry.Parse(Icons.ChevronRight),
            Width = 12,
            Height = 12,
            FlowDirection = FlowDirection.LeftToRight,
            RenderTransform = new ScaleTransform(-1, 1)
        };
        _prevBtn = new AppButton { Classes = { "ghost", "compact" }, Content = prevIcon };
        ToolTip.SetTip(_prevBtn, LocalizationText.Get("preview.plugin.prev_page"));
        Avalonia.Automation.AutomationProperties.SetName(_prevBtn, LocalizationText.Get("preview.plugin.prev_page"));
        _prevBtn.Click += (_, _) => GoToPage(_currentPageIndex - 1);

        var nextIcon = new PathIcon
        {
            Data = Geometry.Parse(Icons.ChevronRight),
            Width = 12,
            Height = 12
        };
        _nextBtn = new AppButton { Classes = { "ghost", "compact" }, Content = nextIcon };
        ToolTip.SetTip(_nextBtn, LocalizationText.Get("preview.plugin.next_page"));
        Avalonia.Automation.AutomationProperties.SetName(_nextBtn, LocalizationText.Get("preview.plugin.next_page"));
        _nextBtn.Click += (_, _) => GoToPage(_currentPageIndex + 1);

        _pageLabel = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 12,
            MinWidth = 44,
            TextAlignment = TextAlignment.Center,
            [!TextBlock.ForegroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("TextMutedBrush")
        };

        _zoomOutBtn = new AppButton
        {
            Classes = { "ghost", "compact" },
            Content = new PathIcon { Data = Geometry.Parse(Icons.Subtract), Width = 12, Height = 12 },
            IsVisible = openResult.SupportsZoom && !_compact
        };
        ToolTip.SetTip(_zoomOutBtn, LocalizationText.Get("preview.plugin.zoom_out"));
        _zoomOutBtn.Click += (_, _) => SetZoom(_zoomFactor / 1.25);

        _zoomResetBtn = new AppButton
        {
            Classes = { "ghost", "compact" },
            Content = "100%",
            IsVisible = openResult.SupportsZoom && !_compact
        };
        ToolTip.SetTip(_zoomResetBtn, LocalizationText.Get("preview.plugin.zoom_reset"));
        _zoomResetBtn.Click += (_, _) => SetZoom(1.0);

        _zoomInBtn = new AppButton
        {
            Classes = { "ghost", "compact" },
            Content = new PathIcon { Data = Geometry.Parse(Icons.Plus), Width = 12, Height = 12 },
            IsVisible = openResult.SupportsZoom && !_compact
        };
        ToolTip.SetTip(_zoomInBtn, LocalizationText.Get("preview.plugin.zoom_in"));
        _zoomInBtn.Click += (_, _) => SetZoom(_zoomFactor * 1.25);

        _rotateBtn = new AppButton
        {
            Classes = { "ghost", "compact" },
            Content = new PathIcon { Data = Geometry.Parse(Icons.RotateClockwise), Width = 12, Height = 12 },
            IsVisible = !_compact
        };
        ToolTip.SetTip(_rotateBtn, LocalizationText.Get("preview.plugin.rotate"));
        _rotateBtn.Click += (_, _) =>
        {
            _rotationDegrees = (_rotationDegrees + 90) % 360;
            _rotateTransform.Angle = _rotationDegrees;
        };

        var barItems = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _prevBtn, _pageLabel, _nextBtn }
        };
        if (!_compact)
        {
            barItems.Children.Add(_zoomOutBtn);
            barItems.Children.Add(_zoomResetBtn);
            barItems.Children.Add(_zoomInBtn);
            barItems.Children.Add(_rotateBtn);
        }

        var controlBar = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 4, 0, _compact ? 6 : 10),
            Padding = new Thickness(6, 2),
            CornerRadius = new CornerRadius(10),
            [!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("SurfaceElevatedBrush"),
            [!Border.BoxShadowProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ControlSurfaceShadow"),
            Child = barItems,
            IsVisible = PageCount > 1 || (openResult.SupportsZoom && !_compact) || !_compact
        };

        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children =
            {
                new Panel { Children = { _imageScroll, _loadingOverlay, _errorOverlay } },
                SetRow(controlBar, 1)
            }
        };

        ActualThemeVariantChanged += (_, _) => ThemeChangedCount++;
        SizeChanged += OnViewportSizeChanged;
        UpdatePagerControls();
        QueueRenderCurrentPage(force: false);
    }

    private static T SetRow<T>(T control, int row) where T : Control
    {
        Grid.SetRow(control, row);
        return control;
    }

    public void GoToPage(int pageIndex)
    {
        var clamped = Math.Clamp(pageIndex, 0, PageCount - 1);
        if (clamped == _currentPageIndex) return;
        _currentPageIndex = clamped;
        UpdatePagerControls();
        QueueRenderCurrentPage(force: false);
    }

    private void SetZoom(double factor)
    {
        _zoomFactor = Math.Clamp(factor, 0.5, 4.0);
        _zoomResetBtn.Content = $"{(int)Math.Round(_zoomFactor * 100)}%";
        ApplyImageSize();
        QueueRenderCurrentPage(force: false);
    }

    private void ApplyImageSize()
    {
        if (Math.Abs(_zoomFactor - 1.0) < 0.01)
        {
            _imageScroll.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
            _imageScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled;
            _pageImage.ClearValue(WidthProperty);
            _pageImage.ClearValue(HeightProperty);
            _pageImage.Stretch = Stretch.Uniform;
        }
        else if (Bounds.Width > 0 && Bounds.Height > 0)
        {
            _imageScroll.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
            _imageScroll.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
            _pageImage.Width = Math.Max(120, Bounds.Width * _zoomFactor);
            _pageImage.ClearValue(HeightProperty);
            _pageImage.Stretch = Stretch.Uniform;
        }
    }

    private void UpdatePagerControls()
    {
        _pageLabel.Text = $"{_currentPageIndex + 1} / {PageCount}";
        _prevBtn.IsEnabled = _currentPageIndex > 0;
        _nextBtn.IsEnabled = _currentPageIndex < PageCount - 1;
    }

    private void OnViewportSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_disposed) return;
        var (qw, qh) = ComputeQuantizedTargetPixels();
        if (qw == _lastQuantizedW && qh == _lastQuantizedH) return;
        _resizeDebounceCts?.Cancel();
        _resizeDebounceCts?.Dispose();
        _resizeDebounceCts = new CancellationTokenSource();
        var token = _resizeDebounceCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(120, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested && !_disposed)
                    Dispatcher.UIThread.Post(() => QueueRenderCurrentPage(force: false));
            }
            catch (OperationCanceledException) { }
        });
    }

    private (int WidthPx, int HeightPx) ComputeQuantizedTargetPixels()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var rawW = (int)Math.Ceiling(Math.Max(Bounds.Width > 0 ? Bounds.Width : (_compact ? 280 : 960), 200) * scaling * _zoomFactor);
        var rawH = (int)Math.Ceiling(Math.Max(Bounds.Height > 0 ? Bounds.Height : (_compact ? 200 : 720), 160) * scaling * _zoomFactor);
        return (PreviewDiskCache.QuantizeDimension(rawW), PreviewDiskCache.QuantizeDimension(rawH));
    }

    private void QueueRenderCurrentPage(bool force)
    {
        if (_disposed) return;
        var (qw, qh) = ComputeQuantizedTargetPixels();
        _lastQuantizedW = qw;
        _lastQuantizedH = qh;
        var memKey = new PreviewPageCacheKey(_currentPageIndex, qw, qh);

        if (!force && _memoryCache.TryGet(memKey, out var cachedBitmap) && cachedBitmap != null)
        {
            _errorOverlay.IsVisible = false;
            _loadingOverlay.IsVisible = false;
            _pageImage.Source = cachedBitmap;
            return;
        }

        // Latest-wins coalescing: never send cancel to kill the shared worker on ordinary flips/resizes.
        _pendingRender = (_currentPageIndex, qw, qh);
        if (!_renderInFlight)
            _ = DrainPendingRenderLoopAsync(force);
    }

    private async Task DrainPendingRenderLoopAsync(bool forceFirst)
    {
        _renderInFlight = true;
        var force = forceFirst;
        try
        {
            while (!_disposed && _pendingRender is { } job)
            {
                _pendingRender = null;
                var currentForce = force;
                force = false;
                await RenderSinglePageAsync(job.PageIndex, job.W, job.H, currentForce);
            }
        }
        finally
        {
            _renderInFlight = false;
        }
    }

    private async Task RenderSinglePageAsync(int pageIndex, int qw, int qh, bool force)
    {
        if (_disposed) return;
        var seq = Interlocked.Increment(ref _renderSeq);
        var memKey = new PreviewPageCacheKey(pageIndex, qw, qh);
        var diskKey = PreviewDiskCache.ComputePageKey(
            _provider.PluginId,
            _provider.PluginVersion,
            _resolvedPath,
            _fileSize,
            _lastWriteUtcTicks,
            pageIndex,
            qw,
            qh);

        _errorOverlay.IsVisible = false;
        _loadingOverlay.IsVisible = true;

        try
        {
            // 1. Check persistent disk cache first (zero worker launch on cache hit).
            if (!force && _diskCache.TryGetPageBytes(_provider.PluginId, diskKey, _resolvedPath, out var diskBytes) && diskBytes != null)
            {
                var decoded = await Task.Run(() => BoundedImageDecoder.Decode(diskBytes, Math.Max(qw, qh), CancellationToken.None))
                    .WaitAsync(PreviewLimits.ImageDecodeTimeout);
                if (decoded != null)
                {
                    ApplyRenderedBitmap(seq, memKey, pageIndex, decoded);
                    return;
                }
            }

            // 2. Render statelessly via shared worker pool (self-contained request carrying File, no theme).
            var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var culture = LocalizationService.Current?.Culture.Name ?? "zh-CN";
            RenderCallCount++;

            var loaded = await _pool.RunAsync(_provider.PluginId, async (backend, _) =>
            {
                var file = backend.StageInput(_sessionId, _resolvedPath, _provider.MaxFileBytes);
                var req = new PluginPreviewRenderRequest(
                    _sessionId,
                    _provider.ProviderId,
                    file,
                    pageIndex,
                    qw,
                    qh,
                    scaling,
                    $"/work/preview/{_sessionId}",
                    seq,
                    culture);
                var result = await backend.RenderAsync(req, PreviewLimits.PluginRenderTimeout, CancellationToken.None)
                    .ConfigureAwait(false);
                return await PreviewImageLoader.LoadContainedAsync(
                    backend.WorkDirectory,
                    _sessionId,
                    result.Path,
                    Math.Max(qw, qh),
                    CancellationToken.None).ConfigureAwait(false);
            });

            if (_disposed)
            {
                loaded.Bitmap.Dispose();
                return;
            }

            _diskCache.PutPageBytes(_provider.PluginId, diskKey, _resolvedPath, loaded.EncodedBytes);
            ApplyRenderedBitmap(seq, memKey, pageIndex, loaded.Bitmap);
        }
        catch (Exception ex)
        {
            if (_disposed || seq != Volatile.Read(ref _renderSeq)) return;
            _loadingOverlay.IsVisible = false;
            // After open succeeds, single-page render errors stay local with retry and never swap renderers.
            _errorText.Text = LocalizationText.Get("preview.plugin.page_failed", ex.Message);
            _errorOverlay.IsVisible = true;
        }
    }

    private void ApplyRenderedBitmap(long seq, PreviewPageCacheKey memKey, int pageIndex, Bitmap bitmap)
    {
        if (_disposed)
        {
            bitmap.Dispose();
            return;
        }
        _memoryCache.Put(memKey, bitmap);
        if (seq == Volatile.Read(ref _renderSeq) && pageIndex == _currentPageIndex)
        {
            _pageImage.Source = bitmap;
            _loadingOverlay.IsVisible = false;
            _errorOverlay.IsVisible = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SizeChanged -= OnViewportSizeChanged;
        _resizeDebounceCts?.Cancel();
        _resizeDebounceCts?.Dispose();
        _resizeDebounceCts = null;
        _pageImage.Source = null;
        _memoryCache.Dispose();

        // Best-effort stateless cleanup hook on the shared pool (never throws).
        _ = _pool.RunAsync(_provider.PluginId, async (backend, _) =>
        {
            try
            {
                await backend.CloseAsync(
                    new PluginPreviewCloseRequest(_sessionId, _provider.ProviderId),
                    PreviewLimits.PluginCloseTimeout,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally
            {
                backend.CleanupSession(_sessionId);
            }
            return true;
        });
    }
}
