#if WINDOWS
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Services;
using MacExplorer.Services.Preview;

namespace MacExplorer.Platforms.Windows.Native;

internal sealed class WindowsPdfContinuousPreviewView : UserControl, INativeEmbeddedPreviewView
{
    private readonly WindowsPdfPreviewNative.PdfSession _session;
    private readonly PdfPageEntry[] _pages;
    private readonly double[] _aspectRatios;
    private readonly bool[] _aspectKnown;
    private readonly ItemsControl _pagesControl;
    private readonly ScrollViewer _scroll;
    private readonly HashSet<int> _desiredPages = new();
    private readonly HashSet<int> _loadedPages = new();
    private readonly HashSet<int> _failedPages = new();
    private readonly List<int> _loadedScratch = new();
    private readonly Queue<int> _renderQueue = new();
    private readonly HashSet<int> _queuedPages = new();
    private readonly CancellationTokenSource _lifetime = new();
    private (int Index, CancellationTokenSource Source)? _activeRender;
    private int _renderActive;
    private int _navGeneration;
    private int _visibleFirst;
    private int _visibleLastExclusive;
    private long _loadedBitmapBytes;
    private bool _draining;
    private int _maxEdge;
    private bool _disposed;

    public Control View => this;
    public bool IsReady => !_disposed;
    public bool RequiresBottomToolbarInset => false;
    public event Action<Key>? KeyForwarded { add { } remove { } }
    public event Action<PreviewOutcome>? StateChanged;

    public WindowsPdfContinuousPreviewView(WindowsPdfPreviewNative.PdfSession session, int maxEdgePx)
    {
        _session = session;
        _maxEdge = Math.Clamp(maxEdgePx, 640, BoundedImageDecoder.MaxOutputEdge);
        var pageCount = (int)Math.Min(session.PageCount, (uint)PreviewLimits.MaxPreviewPages);
        _pages = new PdfPageEntry[pageCount];
        _aspectRatios = new double[pageCount];
        _aspectKnown = new bool[pageCount];
        for (var index = 0; index < pageCount; index++)
        {
            _pages[index] = new PdfPageEntry(index);
            _aspectRatios[index] = PdfContinuousLayout.DefaultPageAspectRatio;
        }

        _pagesControl = new ItemsControl
        {
            ItemsSource = _pages,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<PdfPageEntry>((_, _) =>
            {
                var tile = new PdfPageTile(this);
                var card = new Border
                {
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(PdfContinuousLayout.PageCornerRadius),
                    MaxWidth = PdfContinuousLayout.MaxPageWidth,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    ClipToBounds = false,
                    Margin = new Thickness(
                        PdfContinuousLayout.HorizontalPageMargin,
                        0,
                        PdfContinuousLayout.HorizontalPageMargin,
                        PdfContinuousLayout.VerticalPageGap),
                    Child = tile
                };
                IDisposable? shadowSub = null;
                card.AttachedToVisualTree += (_, _) =>
                {
                    shadowSub?.Dispose();
                    shadowSub = card.Bind(Border.BoxShadowProperty, card.GetResourceObservable("SettingsSurfaceShadow"));
                };
                card.DetachedFromVisualTree += (_, _) =>
                {
                    shadowSub?.Dispose();
                    shadowSub = null;
                };
                return card;
            }),
            Margin = new Thickness(0, PdfContinuousLayout.VerticalInset, 0, PdfContinuousLayout.VerticalInset),
            Focusable = false
        };
        _scroll = new ScrollViewer
        {
            Content = _pagesControl,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            AllowAutoHide = true,
            Background = Brushes.Transparent,
            Focusable = true
        };
        _scroll.Bind(TemplatedControl.BackgroundProperty, _scroll.GetResourceObservable("SurfaceMutedBrush"));
        _scroll.ScrollChanged += OnScrollChanged;
        _scroll.SizeChanged += OnSizeChanged;
        Content = _scroll;

        StateChanged?.Invoke(PreviewOutcome.Ready);
        _ = Task.Run(() => LoadPageAspectsAsync(_lifetime.Token));
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => UpdateVisiblePages();

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateVisiblePages();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Dispatcher.UIThread.Post(UpdateVisiblePages, DispatcherPriority.Loaded);
    }

    private async Task LoadPageAspectsAsync(CancellationToken token)
    {
        var batch = new List<(int Index, double AspectRatio)>(16);
        try
        {
            for (uint index = 0; index < (uint)_pages.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                // Yield to active page rendering so page 0 / visible pages aren't starved on _session._gate.
                var waitRounds = 0;
                while (!token.IsCancellationRequested && Volatile.Read(ref _renderActive) != 0 && waitRounds++ < 15)
                    await Task.Delay(20, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) break;
                if (_session.TryGetPageSize(index, out var width, out var height))
                {
                    batch.Add(((int)index, PdfContinuousLayout.NormalizeAspectRatio(height / width)));
                    if (batch.Count >= 16)
                    {
                        var next = batch.ToArray();
                        batch.Clear();
                        await Dispatcher.UIThread.InvokeAsync(
                            () => ApplyPageAspects(next),
                            DispatcherPriority.Background);
                    }
                }
            }
            if (batch.Count > 0)
            {
                var next = batch.ToArray();
                await Dispatcher.UIThread.InvokeAsync(
                    () => ApplyPageAspects(next),
                    DispatcherPriority.Background);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void ApplyPageAspects((int Index, double AspectRatio)[] batch)
    {
        if (_disposed) return;
        var changed = false;
        foreach (var (index, aspectRatio) in batch)
            changed |= ApplyPageAspect(index, aspectRatio);
        if (changed)
            UpdateVisiblePages();
    }

    private bool ApplyPageAspect(int index, double aspectRatio)
    {
        if (index < 0 || index >= _pages.Length) return false;
        _aspectKnown[index] = true;
        aspectRatio = PdfContinuousLayout.NormalizeAspectRatio(aspectRatio);
        if (Math.Abs(_aspectRatios[index] - aspectRatio) < 0.0001) return false;
        _aspectRatios[index] = aspectRatio;
        _pages[index].AspectRatio = aspectRatio;
        return true;
    }

    private void UpdateVisiblePages()
    {
        if (_disposed || _pages.Length == 0) return;
        var viewportWidth = _scroll.Viewport.Width;
        var viewportHeight = _scroll.Viewport.Height;
        if (viewportWidth <= 0 || viewportHeight <= 0) return;

        var (first, lastExclusive) = PdfContinuousLayout.VisibleRange(
            _aspectRatios,
            viewportWidth,
            _scroll.Offset.Y,
            viewportHeight);
        _visibleFirst = first;
        _visibleLastExclusive = lastExclusive;
        var desiredFirst = Math.Max(0, first - 1);
        var desiredEnd = Math.Min(_pages.Length, lastExclusive + 1);

        _desiredPages.Clear();
        for (var index = desiredFirst; index < desiredEnd; index++)
            _desiredPages.Add(index);

        if (_activeRender is { } active && !_desiredPages.Contains(active.Index))
            active.Source.Cancel();

        _loadedScratch.Clear();
        foreach (var loaded in _loadedPages)
        {
            if (!_desiredPages.Contains(loaded))
                _loadedScratch.Add(loaded);
        }
        for (var i = 0; i < _loadedScratch.Count; i++)
            ReleasePage(_loadedScratch[i]);
        _loadedScratch.Clear();
        EnforceMemoryBudget();

        _renderQueue.Clear();
        _queuedPages.Clear();
        if (lastExclusive > first)
        {
            for (var index = first; index < lastExclusive; index++)
                QueuePage(index);
            if (lastExclusive - first < PreviewLimits.MaxMemoryPagesPerHost)
            {
                if (first > 0) QueuePage(first - 1);
                if (lastExclusive < _pages.Length && lastExclusive - first + 1 < PreviewLimits.MaxMemoryPagesPerHost)
                    QueuePage(lastExclusive);
            }
        }
        EnsureRenderLoop();
    }

    private void EnforceMemoryBudget(int protectedIndex = -1)
    {
        while (_loadedPages.Count > PreviewLimits.MaxMemoryPagesPerHost
            || _loadedBitmapBytes > PreviewLimits.MaxMemoryBitmapBytesPerHost)
        {
            var center = (_visibleFirst + _visibleLastExclusive - 1) / 2.0;
            var victim = -1;
            var victimIsVisible = true;
            var victimDistance = -1.0;

            foreach (var index in _loadedPages)
            {
                if (index == protectedIndex && _loadedPages.Count > 1)
                    continue;
                var isVisible = index >= _visibleFirst && index < _visibleLastExclusive;
                // Keep strictly visible pages over overscan; avoid evicting the sole remaining visible page.
                if (isVisible && _loadedPages.Count <= 1)
                    continue;
                var distance = Math.Abs(index - center);
                if (victim < 0
                    || (victimIsVisible && !isVisible)
                    || (victimIsVisible == isVisible && distance > victimDistance))
                {
                    victim = index;
                    victimIsVisible = isVisible;
                    victimDistance = distance;
                }
            }

            if (victim < 0)
                break;
            ReleasePage(victim);
        }
    }

    private void OnPageTileAttached(int index)
    {
        if (!_disposed && _desiredPages.Contains(index))
        {
            QueuePage(index);
            EnsureRenderLoop();
        }
    }

    private void QueuePage(int index)
    {
        if (_disposed || !_desiredPages.Contains(index) || _pages[index].Bitmap != null
            || _failedPages.Contains(index) || _activeRender?.Index == index || !_queuedPages.Add(index))
            return;
        _renderQueue.Enqueue(index);
    }

    private void ReleasePage(int index)
    {
        var entry = _pages[index];
        var bitmap = entry.Bitmap;
        _loadedPages.Remove(index);
        if (bitmap == null) return;
        _loadedBitmapBytes = Math.Max(0, _loadedBitmapBytes - BitmapBytes(bitmap));
        entry.Bitmap = null;
        bitmap.Dispose();
    }

    private static long BitmapBytes(Bitmap bitmap)
        => (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;

    private void EnsureRenderLoop()
    {
        if (_disposed || _draining || _renderQueue.Count == 0) return;
        _draining = true;
        _ = DrainRenderQueueAsync();
    }

    private async Task DrainRenderQueueAsync()
    {
        try
        {
            while (!_disposed && _renderQueue.Count > 0)
            {
                var index = _renderQueue.Dequeue();
                _queuedPages.Remove(index);
                if (!_desiredPages.Contains(index) || _pages[index].Bitmap != null || _failedPages.Contains(index))
                    continue;

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _activeRender = (index, cts);
                Volatile.Write(ref _renderActive, 1);
                var edge = _maxEdge;
                Bitmap? bitmap = null;
                var failed = false;
                try
                {
                    bitmap = await Task.Run(() =>
                    {
                        var token = cts.Token;
                        if (token.IsCancellationRequested) return null;
                        using var bytes = _session.RenderPagePng((uint)index, edge, token);
                        if (bytes == null || token.IsCancellationRequested) return null;
                        return BoundedImageDecoder.DecodeNative(bytes, edge, token);
                    });
                }
                catch (OperationCanceledException)
                {
                    // Handled below based on cts.IsCancellationRequested.
                }
                catch (Exception)
                {
                    failed = true;
                    _failedPages.Add(index);
                }
                finally
                {
                    if (_activeRender is { } active
                        && active.Index == index
                        && ReferenceEquals(active.Source, cts))
                    {
                        _activeRender = null;
                        Volatile.Write(ref _renderActive, 0);
                    }
                }

                var canceled = cts.IsCancellationRequested;
                if (bitmap != null && !failed && !_disposed && !canceled
                    && _desiredPages.Contains(index) && _pages[index].Bitmap == null)
                {
                    _pages[index].Bitmap = bitmap;
                    _loadedPages.Add(index);
                    _loadedBitmapBytes += BitmapBytes(bitmap);
                    EnforceMemoryBudget(protectedIndex: index);
                    continue;
                }
                bitmap?.Dispose();
                if (!failed && canceled && !_disposed && _desiredPages.Contains(index) && _pages[index].Bitmap == null)
                    QueuePage(index);
            }
        }
        finally
        {
            _draining = false;
            Volatile.Write(ref _renderActive, 0);
            if (!_disposed && _renderQueue.Count > 0)
                EnsureRenderLoop();
        }
    }

    public void SetOccluded(bool occluded) { }

    public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null) { }

    public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
    {
        var pageWidthDip = PdfContinuousLayout.PageWidth(widthDip);
        var targetDip = Math.Min(Math.Max(widthDip, heightDip),
            Math.Ceiling(pageWidthDip * PdfContinuousLayout.DefaultPageAspectRatio));
        var next = Math.Clamp((int)Math.Ceiling(Math.Max(pageWidthDip, targetDip) * renderScaling), 640, BoundedImageDecoder.MaxOutputEdge);
        if (Math.Abs(next - _maxEdge) >= 256)
            _maxEdge = next;
    }

    public void RestoreHostFocus(TopLevel? topLevel) { }

    public void NavigateTo(int page, string? query)
    {
        if (_disposed || _pages.Length == 0) return;
        var index = Math.Clamp(page - 1, 0, _pages.Length - 1);
        var navGen = Interlocked.Increment(ref _navGeneration);
        _ = ScrollToPageAsync(index, navGen);
    }

    private async Task ScrollToPageAsync(int index, int navGen)
    {
        var token = _lifetime.Token;
        if (!_aspectKnown[index])
        {
            var aspectRatio = await Task.Run(() =>
            {
                if (token.IsCancellationRequested) return 0d;
                return _session.TryGetPageSize((uint)index, out var width, out var height)
                    ? PdfContinuousLayout.NormalizeAspectRatio(height / width)
                    : 0d;
            });
            if (token.IsCancellationRequested || _disposed || navGen != Volatile.Read(ref _navGeneration)) return;
            if (aspectRatio > 0)
                await Dispatcher.UIThread.InvokeAsync(() => ApplyPageAspect(index, aspectRatio));
        }
        if (_disposed || token.IsCancellationRequested || navGen != Volatile.Read(ref _navGeneration)) return;
        await Dispatcher.UIThread.InvokeAsync(
            () => ScrollToPageOnUi(index, navGen),
            DispatcherPriority.Loaded);
    }

    private void ScrollToPageOnUi(int index, int navGen)
    {
        if (_disposed || navGen != Volatile.Read(ref _navGeneration) || index < 0 || index >= _pages.Length) return;
        var viewportWidth = Math.Max(_scroll.Viewport.Width, _scroll.Bounds.Width);
        if (viewportWidth > 0 && _scroll.Extent.Height > 0)
        {
            var pageTop = PdfContinuousLayout.PageTop(_aspectRatios, viewportWidth, index);
            var maximum = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Vector(0, Math.Clamp(pageTop, 0, maximum));
        }
        _pagesControl.ScrollIntoView(index);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || navGen != Volatile.Read(ref _navGeneration)) return;
            _pagesControl.ContainerFromIndex(index)?.BringIntoView();
            viewportWidth = Math.Max(_scroll.Viewport.Width, _scroll.Bounds.Width);
            if (viewportWidth <= 0 || _scroll.Extent.Height <= 0) return;
            var pageTop = PdfContinuousLayout.PageTop(_aspectRatios, viewportWidth, index);
            var maximum = Math.Max(0, _scroll.Extent.Height - _scroll.Viewport.Height);
            _scroll.Offset = new Vector(0, Math.Clamp(pageTop, 0, maximum));
        }, DispatcherPriority.Loaded);
    }

    public void Play() { }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _navGeneration);
        _lifetime.Cancel();
        _activeRender?.Source.Cancel();
        Volatile.Write(ref _renderActive, 0);
        _scroll.ScrollChanged -= OnScrollChanged;
        _scroll.SizeChanged -= OnSizeChanged;
        _pagesControl.ItemsSource = null;
        _scroll.Content = null;
        Content = null;
        _renderQueue.Clear();
        _queuedPages.Clear();
        _desiredPages.Clear();
        _failedPages.Clear();
        _loadedScratch.Clear();
        foreach (var index in _loadedPages)
            _loadedScratch.Add(index);
        for (var i = 0; i < _loadedScratch.Count; i++)
            ReleasePage(_loadedScratch[i]);
        _loadedScratch.Clear();
        _loadedPages.Clear();
        _loadedBitmapBytes = 0;
        _session.Dispose();
        _lifetime.Dispose();
    }

    private sealed class PdfPageEntry : INotifyPropertyChanged
    {
        private double _aspectRatio = PdfContinuousLayout.DefaultPageAspectRatio;
        private Bitmap? _bitmap;

        public PdfPageEntry(int index) => Index = index;

        public int Index { get; }

        public double AspectRatio
        {
            get => _aspectRatio;
            set
            {
                var next = PdfContinuousLayout.NormalizeAspectRatio(value);
                if (Math.Abs(_aspectRatio - next) < 0.0001) return;
                _aspectRatio = next;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AspectRatio)));
            }
        }

        public Bitmap? Bitmap
        {
            get => _bitmap;
            set
            {
                if (ReferenceEquals(_bitmap, value)) return;
                _bitmap = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Bitmap)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class PdfPageTile : Control
    {
        private readonly WindowsPdfContinuousPreviewView _owner;
        private PdfPageEntry? _entry;
        private bool _attached;

        public PdfPageTile(WindowsPdfContinuousPreviewView owner)
        {
            _owner = owner;
            Focusable = false;
            RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
            DataContextChanged += (_, _) => BindEntry();
        }

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _attached = true;
            base.OnAttachedToVisualTree(e);
            BindEntry();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _attached = false;
            Subscribe(null);
            base.OnDetachedFromVisualTree(e);
        }

        private void BindEntry()
        {
            if (!_attached) return;
            Subscribe(DataContext as PdfPageEntry);
            InvalidateMeasure();
            InvalidateVisual();
            if (_entry != null)
                _owner.OnPageTileAttached(_entry.Index);
        }

        private void Subscribe(PdfPageEntry? entry)
        {
            if (ReferenceEquals(_entry, entry)) return;
            if (_entry != null)
                _entry.PropertyChanged -= OnEntryChanged;
            _entry = entry;
            if (_entry != null)
                _entry.PropertyChanged += OnEntryChanged;
        }

        private void OnEntryChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PdfPageEntry.AspectRatio))
                InvalidateMeasure();
            else if (e.PropertyName == nameof(PdfPageEntry.Bitmap))
                InvalidateVisual();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var width = double.IsFinite(availableSize.Width) && availableSize.Width > 0
                ? availableSize.Width
                : 612;
            return new Size(width, width * (_entry?.AspectRatio ?? PdfContinuousLayout.DefaultPageAspectRatio));
        }

        public override void Render(DrawingContext context)
        {
            var bounds = Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            using var roundedClip = context.PushClip(new RoundedRect(bounds, PdfContinuousLayout.PageCornerRadius));
            context.FillRectangle(Brushes.White, bounds);
            if (_entry?.Bitmap is not { } bitmap) return;

            var source = new Rect(bitmap.Size);
            if (source.Width <= 0 || source.Height <= 0) return;
            var scale = Math.Min(bounds.Width / source.Width, bounds.Height / source.Height);
            if (!double.IsFinite(scale) || scale <= 0) return;
            var width = source.Width * scale;
            var height = source.Height * scale;
            var destination = new Rect(
                (bounds.Width - width) / 2,
                (bounds.Height - height) / 2,
                width,
                height);
            context.DrawImage(bitmap, source, destination);
        }
    }
}
#endif
