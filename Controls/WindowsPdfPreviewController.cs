using MacExplorer.Services;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
#if WINDOWS
using MacExplorer.Platforms.Windows.Native;
#endif

namespace MacExplorer.AwAUI.Controls;

internal enum WindowsPdfLoadState
{
    Loading,
    Ready,
    PasswordProtected,
    Failed,
    UnsupportedPlatform
}

internal readonly record struct WindowsPdfOpenResult(
    WindowsPdfLoadState State,
    int PageCount);

internal readonly record struct WindowsPdfRenderJob(
    int PageIndex,
    int MaxEdgePx,
    int Generation);

internal readonly record struct WindowsPdfRenderWindow(
    int First,
    int LastExclusive,
    double TopSpacerHeight,
    double BottomSpacerHeight);

internal sealed class WindowsPdfPageSlot
{
    public WindowsPdfPageSlot(int index) => Index = index;

    public int Index { get; }
    public double AspectRatio { get; set; } = PdfContinuousLayout.DefaultPageAspectRatio;
    public ImageSource? ImageSource { get; set; }
    public long MemoryBytes { get; set; }
    public int RenderedMaxEdge { get; set; }
    public bool Failed { get; set; }
}

internal interface IWindowsPdfSession : IDisposable
{
    int PageCount { get; }
    bool TryGetPageSize(int pageIndex, out double width, out double height);
    byte[]? RenderPagePng(int pageIndex, int maxEdgePx, CancellationToken token);
}

internal interface IWindowsPdfSessionFactory
{
    bool IsPlatformSupported { get; }
    IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected);
}

#if WINDOWS
internal sealed class NativeWindowsPdfSessionFactory : IWindowsPdfSessionFactory
{
    public static NativeWindowsPdfSessionFactory Instance { get; } = new();

    public bool IsPlatformSupported => true;

    public IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
    {
        var session = WindowsPdfPreviewNative.PdfSession.TryOpen(path, token, out isPasswordProtected);
        return session == null ? null : new NativeWindowsPdfSession(session);
    }

    private sealed class NativeWindowsPdfSession(WindowsPdfPreviewNative.PdfSession session) : IWindowsPdfSession
    {
        private readonly WindowsPdfPreviewNative.PdfSession _session = session;

        public int PageCount => (int)Math.Min(_session.PageCount, (uint)int.MaxValue);

        public bool TryGetPageSize(int pageIndex, out double width, out double height)
        {
            if (pageIndex < 0)
            {
                width = 0;
                height = 0;
                return false;
            }
            return _session.TryGetPageSize((uint)pageIndex, out width, out height);
        }

        public byte[]? RenderPagePng(int pageIndex, int maxEdgePx, CancellationToken token)
        {
            if (pageIndex < 0 || token.IsCancellationRequested)
                return null;
            using var png = _session.RenderPagePng((uint)pageIndex, maxEdgePx, token);
            if (png == null || png.Size <= 0 || token.IsCancellationRequested)
                return null;
            return png.ToArray();
        }

        public void Dispose() => _session.Dispose();
    }
}
#else
internal sealed class UnsupportedWindowsPdfSessionFactory : IWindowsPdfSessionFactory
{
    public static UnsupportedWindowsPdfSessionFactory Instance { get; } = new();

    public bool IsPlatformSupported => false;

    public IWindowsPdfSession? TryOpen(string path, CancellationToken token, out bool isPasswordProtected)
    {
        isPasswordProtected = false;
        return null;
    }
}
#endif

/// <summary>
/// Owns an <see cref="IWindowsPdfSession"/> strictly on a single dedicated background thread so
/// TryOpen, TryGetPageSize, RenderPagePng, and Dispose execute sequentially on one thread and
/// never overlap concurrently. Render jobs always preempt background page-size probing.
/// </summary>
internal sealed class WindowsPdfSessionWorker : IDisposable
{
    private const int AspectBatchSize = 16;

    private readonly string _path;
    private readonly IWindowsPdfSessionFactory _factory;
    private readonly int _maxPreviewPages;
    private readonly Action<WindowsPdfOpenResult> _onOpenCompleted;
    private readonly Action<(int Index, double AspectRatio)[]> _onAspectsBatch;
    private readonly Action<int, int, int, byte[]?, bool, bool> _onRenderCompleted;

    private readonly object _gate = new();
    private readonly Queue<WindowsPdfRenderJob> _renderQueue = new();
    private readonly Queue<int> _priorityAspectQueue = new();
    private readonly HashSet<int> _probedAspects = new();
    private readonly HashSet<int> _desiredPages = new();
    private readonly HashSet<int> _deliveredPages = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Thread? _thread;
    private CancellationTokenSource? _activeRenderCts;
    private int _activeRenderPageIndex = -1;
    private bool _started;
    private bool _shutdown;
    private int _totalPages;
    private int _nextAspectIndex;

    public WindowsPdfSessionWorker(
        string path,
        IWindowsPdfSessionFactory factory,
        int maxPreviewPages,
        Action<WindowsPdfOpenResult> onOpenCompleted,
        Action<(int Index, double AspectRatio)[]> onAspectsBatch,
        Action<int, int, int, byte[]?, bool, bool> onRenderCompleted)
    {
        _path = path;
        _factory = factory;
        _maxPreviewPages = Math.Max(1, maxPreviewPages);
        _onOpenCompleted = onOpenCompleted;
        _onAspectsBatch = onAspectsBatch;
        _onRenderCompleted = onRenderCompleted;
    }

    public Task Completion => _completion.Task;

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _shutdown) return;
            _started = true;
            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "WindowsPdfSessionWorker"
            };
            _thread.Start();
        }
    }

    public void UpdateDesiredAndQueue(
        IReadOnlyCollection<int> desiredPages,
        IReadOnlyList<WindowsPdfRenderJob> jobs,
        IReadOnlyList<int>? evictedPages = null)
    {
        CancellationTokenSource? cancelActive = null;
        lock (_gate)
        {
            if (_shutdown) return;

            _desiredPages.Clear();
            foreach (var index in desiredPages)
                _desiredPages.Add(index);

            if (evictedPages != null)
            {
                for (var i = 0; i < evictedPages.Count; i++)
                    _deliveredPages.Remove(evictedPages[i]);
            }

            // Drop delivered marks for any page outside the desired window.
            if (_deliveredPages.Count > 0)
                _deliveredPages.IntersectWith(_desiredPages);

            if (_activeRenderPageIndex >= 0 && !_desiredPages.Contains(_activeRenderPageIndex))
                cancelActive = _activeRenderCts;

            _renderQueue.Clear();
            for (var i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                if (job.PageIndex == _activeRenderPageIndex && cancelActive == null)
                    continue;
                if (_deliveredPages.Contains(job.PageIndex))
                    continue;
                _renderQueue.Enqueue(job);
            }

            Monitor.PulseAll(_gate);
        }

        if (cancelActive != null)
        {
            try { cancelActive.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public void ClearDeliveredPage(int pageIndex)
    {
        lock (_gate)
        {
            _deliveredPages.Remove(pageIndex);
        }
    }

    public void PrioritizeAspectProbe(int pageIndex)
    {
        lock (_gate)
        {
            if (_shutdown || pageIndex < 0 || (_totalPages > 0 && pageIndex >= _totalPages))
                return;
            if (_probedAspects.Contains(pageIndex))
                return;
            _priorityAspectQueue.Enqueue(pageIndex);
            Monitor.PulseAll(_gate);
        }
    }

    public void Dispose()
    {
        bool neverStarted;
        CancellationTokenSource? cancelActive;
        lock (_gate)
        {
            if (_shutdown) return;
            _shutdown = true;
            _renderQueue.Clear();
            _priorityAspectQueue.Clear();
            _desiredPages.Clear();
            _deliveredPages.Clear();
            cancelActive = _activeRenderCts;
            neverStarted = !_started;
            Monitor.PulseAll(_gate);
        }

        if (cancelActive != null)
        {
            try { cancelActive.Cancel(); } catch (ObjectDisposedException) { }
        }
        try { _lifetime.Cancel(); } catch (ObjectDisposedException) { }

        if (neverStarted)
        {
            _lifetime.Dispose();
            _completion.TrySetResult();
        }
    }

    private void RunLoop()
    {
        IWindowsPdfSession? session = null;
        var aspectBatch = new List<(int Index, double AspectRatio)>(AspectBatchSize);
        try
        {
            var openToken = _lifetime.Token;
            if (openToken.IsCancellationRequested)
                return;

            IWindowsPdfSession? opened = null;
            var isPasswordProtected = false;
            try
            {
                opened = _factory.TryOpen(_path, openToken, out isPasswordProtected);
            }
            catch (OperationCanceledException) when (openToken.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                opened = null;
            }

            if (_lifetime.IsCancellationRequested)
            {
                try { opened?.Dispose(); } catch { }
                return;
            }

            session = opened;
            if (session == null)
            {
                var failState = isPasswordProtected
                    ? WindowsPdfLoadState.PasswordProtected
                    : _factory.IsPlatformSupported
                        ? WindowsPdfLoadState.Failed
                        : WindowsPdfLoadState.UnsupportedPlatform;
                _onOpenCompleted(new WindowsPdfOpenResult(failState, 0));
                return;
            }

            var pageCount = Math.Min(session.PageCount, _maxPreviewPages);
            if (pageCount <= 0)
            {
                _onOpenCompleted(new WindowsPdfOpenResult(WindowsPdfLoadState.Failed, 0));
                return;
            }

            lock (_gate)
            {
                _totalPages = pageCount;
            }
            _onOpenCompleted(new WindowsPdfOpenResult(WindowsPdfLoadState.Ready, pageCount));

            while (true)
            {
                WindowsPdfRenderJob renderJob = default;
                var hasRender = false;
                var aspectIndex = -1;
                var isPriorityAspect = false;

                lock (_gate)
                {
                    while (!_shutdown)
                    {
                        if (_renderQueue.Count > 0)
                        {
                            renderJob = _renderQueue.Dequeue();
                            hasRender = true;
                            break;
                        }

                        if (TryDequeueAspectLocked(out aspectIndex, out isPriorityAspect))
                            break;

                        if (aspectBatch.Count > 0)
                            break;

                        Monitor.Wait(_gate);
                    }

                    if (_shutdown)
                        break;
                }

                if (_lifetime.IsCancellationRequested)
                    break;

                if (hasRender)
                {
                    FlushAspectBatch(aspectBatch);
                    ProcessRender(session, renderJob);
                    continue;
                }

                if (aspectIndex >= 0)
                {
                    if (session.TryGetPageSize(aspectIndex, out var w, out var h)
                        && w > 0 && double.IsFinite(w)
                        && h > 0 && double.IsFinite(h))
                    {
                        aspectBatch.Add((aspectIndex, PdfContinuousLayout.NormalizeAspectRatio(h / w)));
                    }

                    bool shouldFlush;
                    lock (_gate)
                    {
                        shouldFlush = isPriorityAspect
                            || aspectIndex < 4
                            || aspectBatch.Count >= AspectBatchSize
                            || _renderQueue.Count > 0
                            || (_priorityAspectQueue.Count == 0 && _nextAspectIndex >= _totalPages);
                    }

                    if (shouldFlush)
                        FlushAspectBatch(aspectBatch);
                }
                else
                {
                    FlushAspectBatch(aspectBatch);
                }
            }
        }
        finally
        {
            // Dispose session strictly on this same single thread after all operations return.
            try { session?.Dispose(); } catch { }
            try { _lifetime.Dispose(); } catch { }
            _completion.TrySetResult();
        }
    }

    private bool TryDequeueAspectLocked(out int pageIndex, out bool isPriority)
    {
        while (_priorityAspectQueue.Count > 0)
        {
            var candidate = _priorityAspectQueue.Dequeue();
            if (candidate >= 0 && candidate < _totalPages && _probedAspects.Add(candidate))
            {
                pageIndex = candidate;
                isPriority = true;
                return true;
            }
        }

        while (_nextAspectIndex < _totalPages)
        {
            var candidate = _nextAspectIndex++;
            if (_probedAspects.Add(candidate))
            {
                pageIndex = candidate;
                isPriority = false;
                return true;
            }
        }

        pageIndex = -1;
        isPriority = false;
        return false;
    }

    private void FlushAspectBatch(List<(int Index, double AspectRatio)> batch)
    {
        if (batch.Count == 0 || _lifetime.IsCancellationRequested)
            return;
        var payload = batch.ToArray();
        batch.Clear();
        _onAspectsBatch(payload);
    }

    private void ProcessRender(IWindowsPdfSession session, WindowsPdfRenderJob job)
    {
        using var renderCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        lock (_gate)
        {
            if (_shutdown || !_desiredPages.Contains(job.PageIndex))
                return;
            _activeRenderPageIndex = job.PageIndex;
            _activeRenderCts = renderCts;
        }

        byte[]? bytes = null;
        var failed = false;
        try
        {
            bytes = session.RenderPagePng(job.PageIndex, job.MaxEdgePx, renderCts.Token);
        }
        catch (OperationCanceledException)
        {
            // Handled via token check below.
        }
        catch
        {
            failed = true;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeRenderCts, renderCts))
                {
                    _activeRenderCts = null;
                    _activeRenderPageIndex = -1;
                }
            }
        }

        var canceled = renderCts.IsCancellationRequested || _lifetime.IsCancellationRequested;
        if (!canceled && !failed && (bytes == null || bytes.Length == 0))
            failed = true;

        if (!canceled && !failed && bytes != null)
        {
            lock (_gate)
            {
                if (!_shutdown && _desiredPages.Contains(job.PageIndex))
                    _deliveredPages.Add(job.PageIndex);
            }
        }

        if (_lifetime.IsCancellationRequested)
            return;

        _onRenderCompleted(
            job.PageIndex,
            job.Generation,
            job.MaxEdgePx,
            canceled || failed ? null : bytes,
            canceled,
            !canceled && failed);
    }
}

/// <summary>
/// Platform-independent state machine for continuous Windows PDF preview.
/// Manages lazy page rendering, edge prefetch (overscan = 1), bounded memory eviction,
/// stale render cancellation, dynamic DPI edge sizing, and clean resource release.
/// </summary>
internal sealed class WindowsPdfPreviewController : IDisposable
{
    private static int s_nextInstanceId;

    private readonly int _instanceId = Interlocked.Increment(ref s_nextInstanceId);
    private readonly string _path;
    private readonly IWindowsPdfSessionFactory _factory;
    private readonly Action<Action> _marshalToUi;
    private readonly int _maxPreviewPages;
    private readonly int _maxMemoryPages;
    private readonly long _maxMemoryBytes;

    private readonly HashSet<int> _desiredPages = new();
    private readonly HashSet<int> _loadedPages = new();
    private readonly HashSet<int> _failedPages = new();
    private readonly List<int> _evictScratch = new();

    private WindowsPdfSessionWorker? _worker;
    private WindowsPdfPageSlot[] _pages = [];
    private double[] _aspectRatios = [];

    private WindowsPdfLoadState _state = WindowsPdfLoadState.Loading;
    private int _visibleFirst;
    private int _visibleLastExclusive;
    private double _viewportWidth;
    private double _viewportHeight;
    private double _offsetY;
    private double _renderScaling = 1.0;
    private int _maxEdge = Math.Clamp(1600, 640, BoundedImageDecoder.MaxOutputEdge);
    private long _loadedMemoryBytes;
    private int _renderGeneration;
    private bool _loadResultNotified;
    private bool _started;
    private bool _disposed;

    public WindowsPdfPreviewController(
        string path,
        IWindowsPdfSessionFactory? factory = null,
        Action<Action>? marshalToUi = null,
        int? maxPreviewPages = null,
        int? maxMemoryPages = null,
        long? maxMemoryBytes = null)
    {
        _path = path ?? string.Empty;
        _factory = factory ?? DefaultFactory();
        _marshalToUi = marshalToUi ?? (action => action());
        _maxPreviewPages = Math.Max(1, maxPreviewPages ?? PreviewLimits.MaxPreviewPages);
        _maxMemoryPages = Math.Max(1, maxMemoryPages ?? PreviewLimits.MaxMemoryPagesPerHost);
        _maxMemoryBytes = Math.Max(1, maxMemoryBytes ?? PreviewLimits.MaxMemoryBitmapBytesPerHost);
    }

    public event Action? StateChanged;
    public event Action<int>? LoadResultReported;

    public WindowsPdfLoadState State => _state;
    public int PageCount => _pages.Length;
    public IReadOnlyList<WindowsPdfPageSlot> Pages => _pages;
    public IReadOnlyList<double> AspectRatios => _aspectRatios;
    public int VisibleFirst => _visibleFirst;
    public int VisibleLastExclusive => _visibleLastExclusive;
    public int LoadedPageCount => _loadedPages.Count;
    public long LoadedMemoryBytes => _loadedMemoryBytes;
    public int MaxEdgePx => _maxEdge;
    public double ViewportWidth => _viewportWidth;
    public double ViewportHeight => _viewportHeight;
    public double OffsetY => _offsetY;
    public Task WorkerCompletion => _worker?.Completion ?? Task.CompletedTask;

    public static IWindowsPdfSessionFactory DefaultFactory()
    {
#if WINDOWS
        return NativeWindowsPdfSessionFactory.Instance;
#else
        return UnsupportedWindowsPdfSessionFactory.Instance;
#endif
    }

    public void Start()
    {
        if (_disposed || _started) return;
        _started = true;

        if (!_factory.IsPlatformSupported)
        {
            _state = WindowsPdfLoadState.UnsupportedPlatform;
            ReportLoadResultOnce(0);
            StateChanged?.Invoke();
            return;
        }

        if (string.IsNullOrWhiteSpace(_path))
        {
            _state = WindowsPdfLoadState.Failed;
            ReportLoadResultOnce(0);
            StateChanged?.Invoke();
            return;
        }

        _worker = new WindowsPdfSessionWorker(
            _path,
            _factory,
            _maxPreviewPages,
            result => _marshalToUi(() => OnOpenCompleted(result)),
            batch => _marshalToUi(() => ApplyPageAspects(batch)),
            (pageIndex, gen, edge, pngBytes, canceled, failed) =>
                _marshalToUi(() => OnRenderCompleted(pageIndex, gen, edge, pngBytes, canceled, failed)));
        _worker.Start();
    }

    public void UpdateViewport(double viewportWidth, double viewportHeight, double offsetY, double renderScaling = 1.0)
    {
        if (_disposed) return;

        if (double.IsFinite(renderScaling) && renderScaling > 0)
            _renderScaling = renderScaling;

        var clampedWidth = double.IsFinite(viewportWidth) ? viewportWidth : 0;
        var clampedHeight = double.IsFinite(viewportHeight) ? viewportHeight : 0;
        var clampedOffset = double.IsFinite(offsetY) ? Math.Max(0, offsetY) : 0;

        if (clampedWidth > 0 && clampedHeight > 0)
        {
            _viewportWidth = clampedWidth;
            _viewportHeight = clampedHeight;
            _offsetY = clampedOffset;
            UpdateMaxEdge(clampedWidth, clampedHeight, _renderScaling);
            RecomputeVisibleAndSchedule();
        }
    }

    public void PrioritizePage(int pageNumberOneBased)
    {
        if (_disposed || _pages.Length == 0) return;
        var index = Math.Clamp(pageNumberOneBased - 1, 0, _pages.Length - 1);
        _worker?.PrioritizeAspectProbe(index);
        if (_viewportWidth > 0 && _viewportHeight > 0)
        {
            _offsetY = Math.Max(0, PdfContinuousLayout.PageTop(_aspectRatios, _viewportWidth, index) - PdfContinuousLayout.VerticalInset);
            RecomputeVisibleAndSchedule();
        }
    }

    public void RetryPage(int pageIndex)
    {
        if (_disposed || _state != WindowsPdfLoadState.Ready || pageIndex < 0 || pageIndex >= _pages.Length)
            return;
        if (!_failedPages.Remove(pageIndex))
            return;
        _pages[pageIndex].Failed = false;
        _worker?.ClearDeliveredPage(pageIndex);
        RecomputeVisibleAndSchedule();
        StateChanged?.Invoke();
    }

    public WindowsPdfRenderWindow ComputeMaterializedWindow(double effectiveViewportWidth)
    {
        var count = _pages.Length;
        if (count == 0)
            return new WindowsPdfRenderWindow(0, 0, 0, 0);

        int first;
        int lastExclusive;
        if (_viewportWidth > 0 && _viewportHeight > 0)
        {
            var (visFirst, visLast) = PdfContinuousLayout.VisibleRange(
                _aspectRatios,
                effectiveViewportWidth,
                _offsetY,
                _viewportHeight,
                overscan: 2);
            first = visFirst;
            lastExclusive = visLast;
        }
        else
        {
            first = 0;
            lastExclusive = Math.Min(count, 6);
        }

        var topSpacer = first > 0
            ? Math.Max(0, PdfContinuousLayout.PageTop(_aspectRatios, effectiveViewportWidth, first) - PdfContinuousLayout.VerticalInset)
            : 0;
        var totalHeight = Math.Max(0, PdfContinuousLayout.PageTop(_aspectRatios, effectiveViewportWidth, count) - PdfContinuousLayout.VerticalInset);
        var windowEndY = Math.Max(0, PdfContinuousLayout.PageTop(_aspectRatios, effectiveViewportWidth, lastExclusive) - PdfContinuousLayout.VerticalInset);
        var bottomSpacer = Math.Max(0, totalHeight - windowEndY);

        return new WindowsPdfRenderWindow(first, lastExclusive, topSpacer, bottomSpacer);
    }

    public static long EstimateDecodedMemoryBytes(byte[] pngBytes)
    {
        if (pngBytes == null || pngBytes.Length == 0)
            return 0;

        // PNG signature (8 bytes) + IHDR length (4) + "IHDR" (4) + width (4 BE) + height (4 BE) = 24 bytes.
        if (pngBytes.Length >= 24
            && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47
            && pngBytes[4] == 0x0D && pngBytes[5] == 0x0A && pngBytes[6] == 0x1A && pngBytes[7] == 0x0A
            && pngBytes[12] == (byte)'I' && pngBytes[13] == (byte)'H' && pngBytes[14] == (byte)'D' && pngBytes[15] == (byte)'R')
        {
            var width = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(16, 4));
            var height = BinaryPrimitives.ReadUInt32BigEndian(pngBytes.AsSpan(20, 4));
            if (width > 0 && height > 0 && width <= 32768 && height <= 32768)
                return Math.Max(pngBytes.Length, (long)width * height * 4L);
        }

        return pngBytes.Length;
    }

    public static int ComputeTargetMaxEdge(double widthDip, double heightDip, double renderScaling)
    {
        var pageWidthDip = PdfContinuousLayout.PageWidth(widthDip);
        var targetDip = Math.Min(
            Math.Max(widthDip, heightDip),
            Math.Ceiling(pageWidthDip * PdfContinuousLayout.DefaultPageAspectRatio));
        var scale = double.IsFinite(renderScaling) && renderScaling > 0 ? renderScaling : 1.0;
        return Math.Clamp(
            (int)Math.Ceiling(Math.Max(pageWidthDip, targetDip) * scale),
            640,
            BoundedImageDecoder.MaxOutputEdge);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _worker?.Dispose();

        _evictScratch.Clear();
        foreach (var index in _loadedPages)
            _evictScratch.Add(index);
        for (var i = 0; i < _evictScratch.Count; i++)
            ReleasePage(_evictScratch[i]);
        _evictScratch.Clear();

        _loadedPages.Clear();
        _desiredPages.Clear();
        _failedPages.Clear();
        _loadedMemoryBytes = 0;
    }

    private void OnOpenCompleted(WindowsPdfOpenResult result)
    {
        if (_disposed) return;

        if (result.State != WindowsPdfLoadState.Ready || result.PageCount <= 0)
        {
            _state = result.State;
            ReportLoadResultOnce(result.State == WindowsPdfLoadState.PasswordProtected ? 2 : 0);
            StateChanged?.Invoke();
            return;
        }

        var count = Math.Min(result.PageCount, _maxPreviewPages);
        _pages = new WindowsPdfPageSlot[count];
        _aspectRatios = new double[count];
        for (var i = 0; i < count; i++)
        {
            _pages[i] = new WindowsPdfPageSlot(i);
            _aspectRatios[i] = PdfContinuousLayout.DefaultPageAspectRatio;
        }

        _state = WindowsPdfLoadState.Ready;
        ReportLoadResultOnce(1);

        if (_viewportWidth > 0 && _viewportHeight > 0)
            RecomputeVisibleAndSchedule();

        StateChanged?.Invoke();
    }

    private void ApplyPageAspects((int Index, double AspectRatio)[] batch)
    {
        if (_disposed || _state != WindowsPdfLoadState.Ready || batch.Length == 0)
            return;

        var changed = false;
        for (var i = 0; i < batch.Length; i++)
        {
            var (index, aspect) = batch[i];
            if (index < 0 || index >= _pages.Length) continue;
            var normalized = PdfContinuousLayout.NormalizeAspectRatio(aspect);
            if (Math.Abs(_aspectRatios[index] - normalized) < 0.0001) continue;
            _aspectRatios[index] = normalized;
            _pages[index].AspectRatio = normalized;
            changed = true;
        }

        if (changed)
        {
            RecomputeVisibleAndSchedule();
            StateChanged?.Invoke();
        }
    }

    private void UpdateMaxEdge(double widthDip, double heightDip, double renderScaling)
    {
        var next = ComputeTargetMaxEdge(widthDip, heightDip, renderScaling);
        if (Math.Abs(next - _maxEdge) >= 256)
            _maxEdge = next;
    }

    private void RecomputeVisibleAndSchedule()
    {
        if (_disposed || _state != WindowsPdfLoadState.Ready || _pages.Length == 0)
            return;
        if (_viewportWidth <= 0 || _viewportHeight <= 0)
            return;

        var (first, lastExclusive) = PdfContinuousLayout.VisibleRange(
            _aspectRatios,
            _viewportWidth,
            _offsetY,
            _viewportHeight);

        _visibleFirst = first;
        _visibleLastExclusive = lastExclusive;

        var desiredFirst = Math.Max(0, first - 1);
        var desiredEnd = Math.Min(_pages.Length, lastExclusive + 1);

        _desiredPages.Clear();
        for (var i = desiredFirst; i < desiredEnd; i++)
            _desiredPages.Add(i);

        // Evict cached pages outside the desired window.
        _evictScratch.Clear();
        foreach (var loaded in _loadedPages)
        {
            if (!_desiredPages.Contains(loaded))
                _evictScratch.Add(loaded);
        }

        var evictedList = _evictScratch.Count > 0 ? new List<int>(_evictScratch) : null;
        for (var i = 0; i < _evictScratch.Count; i++)
            ReleasePage(_evictScratch[i]);
        _evictScratch.Clear();

        var budgetEvicted = EnforceMemoryBudget(evictedList: out var extraEvicted);
        if (extraEvicted != null)
        {
            evictedList ??= new List<int>(extraEvicted.Count);
            evictedList.AddRange(extraEvicted);
        }

        // Build prioritized render queue: strictly visible pages first, then 1-page edge prefetch.
        var jobs = new List<WindowsPdfRenderJob>();
        var queued = new HashSet<int>();
        var generation = ++_renderGeneration;

        if (lastExclusive > first)
        {
            for (var i = first; i < lastExclusive; i++)
                TryAddRenderJob(i, generation, jobs, queued);

            if (lastExclusive - first < _maxMemoryPages)
            {
                if (first > 0)
                    TryAddRenderJob(first - 1, generation, jobs, queued);
                if (lastExclusive < _pages.Length && lastExclusive - first + 1 < _maxMemoryPages)
                    TryAddRenderJob(lastExclusive, generation, jobs, queued);
            }
        }

        _worker?.UpdateDesiredAndQueue(_desiredPages, jobs, evictedList);

        if (evictedList is { Count: > 0 } || budgetEvicted)
            StateChanged?.Invoke();
    }

    private void TryAddRenderJob(int index, int generation, List<WindowsPdfRenderJob> jobs, HashSet<int> queued)
    {
        if (index < 0 || index >= _pages.Length) return;
        if (!_desiredPages.Contains(index)) return;
        if (_pages[index].ImageSource != null || _failedPages.Contains(index)) return;
        if (!queued.Add(index)) return;

        jobs.Add(new WindowsPdfRenderJob(index, _maxEdge, generation));
    }

    private void OnRenderCompleted(int pageIndex, int generation, int renderedMaxEdge, byte[]? pngBytes, bool canceled, bool failed)
    {
        if (_disposed || _state != WindowsPdfLoadState.Ready || pageIndex < 0 || pageIndex >= _pages.Length)
            return;

        if (failed)
        {
            _failedPages.Add(pageIndex);
            _pages[pageIndex].Failed = true;
            StateChanged?.Invoke();
            return;
        }

        if (canceled || pngBytes == null || pngBytes.Length == 0)
        {
            if (!_disposed && _desiredPages.Contains(pageIndex) && _pages[pageIndex].ImageSource == null && !_failedPages.Contains(pageIndex))
                RecomputeVisibleAndSchedule();
            return;
        }

        if (!_desiredPages.Contains(pageIndex) || _pages[pageIndex].ImageSource != null)
            return;

        var cacheKey = $"win-pdf:{_instanceId}:{pageIndex}:{renderedMaxEdge}";
        var source = ImageSource.FromBytes(pngBytes, cacheKey);
        var estimatedBytes = EstimateDecodedMemoryBytes(pngBytes);

        var slot = _pages[pageIndex];
        slot.ImageSource = source;
        slot.MemoryBytes = estimatedBytes;
        slot.RenderedMaxEdge = renderedMaxEdge;
        slot.Failed = false;

        _loadedPages.Add(pageIndex);
        _loadedMemoryBytes += estimatedBytes;
        EnforceMemoryBudget(out var extraEvicted, protectedIndex: pageIndex);
        if (extraEvicted != null)
        {
            for (var i = 0; i < extraEvicted.Count; i++)
                _worker?.ClearDeliveredPage(extraEvicted[i]);
        }
        StateChanged?.Invoke();
    }

    private bool EnforceMemoryBudget(out List<int>? evictedList, int protectedIndex = -1)
    {
        evictedList = null;
        while (_loadedPages.Count > _maxMemoryPages || _loadedMemoryBytes > _maxMemoryBytes)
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
            evictedList ??= new List<int>();
            evictedList.Add(victim);
        }

        return evictedList != null;
    }

    private void ReleasePage(int index)
    {
        _loadedPages.Remove(index);
        if (index < 0 || index >= _pages.Length) return;
        var slot = _pages[index];
        if (slot.ImageSource == null && slot.MemoryBytes == 0) return;
        _loadedMemoryBytes = Math.Max(0, _loadedMemoryBytes - slot.MemoryBytes);
        slot.ImageSource = null;
        slot.MemoryBytes = 0;
        slot.RenderedMaxEdge = 0;
    }

    private void ReportLoadResultOnce(int code)
    {
        if (_loadResultNotified) return;
        _loadResultNotified = true;
        LoadResultReported?.Invoke(code);
    }
}
