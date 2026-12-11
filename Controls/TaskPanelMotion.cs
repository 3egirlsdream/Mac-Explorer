using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace MacExplorer.Controls;

/// <summary>
/// High-FPS compositor-thread bottom-right emergence transition for the task overlay panel.
/// Snapshots the laid-out panel once (including its shadow) so each frame only composites a single GPU texture.
/// </summary>
internal sealed class TaskPanelMotion : IDisposable
{
    private const double OpenDurationMs = 190;
    private const double CloseDurationMs = 140;
    private const double OpenOffsetY = 16;
    private const double CloseOffsetY = 12;
    private const double OpenMinScale = 0.94;
    private const double CloseMinScale = 0.95;

    private readonly Border _panel;
    private readonly Border _host;
    private CompositionCustomVisual? _visual;
    private TaskCompletionSource? _tcs;
    private int _revision;
    private bool _disposed;
    private bool _isOpenTarget;

    internal bool IsAnimating => _visual != null;
    internal bool TargetOpen => _visual != null ? _isOpenTarget : _panel.IsVisible;

#if DEBUG
    private int _renderedFrames;
    internal int RenderedFrames => Volatile.Read(ref _renderedFrames);
#endif

    internal TaskPanelMotion(Border panel, Border host)
    {
        _panel = panel;
        _host = host;
    }

    internal Task TransitionAsync(bool show, Action? prepareBeforeShow = null)
    {
        if (_disposed) return Task.CompletedTask;

        // Fast path when already animating: smoothly reverse on the existing snapshot with zero re-capture.
        if (_visual is { } activeVisual)
        {
            _isOpenTarget = show;
            _panel.IsHitTestVisible = false;
            var nextRevision = ++_revision;
            _tcs?.TrySetResult();
            var nextTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _tcs = nextTcs;
            activeVisual.SendHandlerMessage(new TransitionTarget(show, nextRevision));
            return nextTcs.Task;
        }

        if (show)
        {
            prepareBeforeShow?.Invoke();
            _panel.IsVisible = true;
            _panel.Opacity = 1;
            (_panel.Parent as Layoutable)?.UpdateLayout();
            _panel.UpdateLayout();
        }
        else if (!_panel.IsVisible)
        {
            return Task.CompletedTask;
        }

        _isOpenTarget = show;
        _panel.IsHitTestVisible = false;

        if (ViewMotion.PrefersReducedMotion
            || ElementComposition.GetElementVisual(_host) is not { } hostVisual
            || TryCaptureSnapshot(out var bitmap, out var origin, out var size, out var scale) == false
            || bitmap == null)
        {
            ApplyFinalState(show);
            return Task.CompletedTask;
        }

        var revision = ++_revision;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _tcs = tcs;

        // Hide the live panel during the compositor snapshot flight so it doesn't re-rasterize its shadow or subtree.
        _panel.Opacity = 0;

        var handler = new PopoverVisualHandler(
            bitmap,
            size,
            scale,
            completedRevision => Dispatcher.UIThread.Post(() => CompleteTransition(completedRevision))
#if DEBUG
            , () => Interlocked.Increment(ref _renderedFrames)
#endif
        );

        var customVisual = hostVisual.Compositor.CreateCustomVisual(handler);
        customVisual.Offset = new Vector3D(origin.X, origin.Y, 0);
        customVisual.Size = new Vector(size.Width, size.Height + OpenOffsetY + 4);
        customVisual.ClipToBounds = false;
        _visual = customVisual;
        ElementComposition.SetElementChildVisual(_host, customVisual);
        customVisual.SendHandlerMessage(new TransitionTarget(show, revision));
        return tcs.Task;
    }

    internal void CancelImmediate()
    {
        if (_visual == null) return;
        var target = _isOpenTarget;
        _revision++;
        ReleaseVisual();
        ApplyFinalState(target);
        var pending = _tcs;
        _tcs = null;
        pending?.TrySetResult();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _revision++;
        ReleaseVisual();
        var pending = _tcs;
        _tcs = null;
        pending?.TrySetResult();
    }

    private void CompleteTransition(int completedRevision)
    {
        if (_disposed || completedRevision != _revision) return;
        var target = _isOpenTarget;
        ReleaseVisual();
        ApplyFinalState(target);
        var pending = _tcs;
        _tcs = null;
        pending?.TrySetResult();
    }

    private void ApplyFinalState(bool show)
    {
        _panel.Opacity = 1;
        _panel.IsVisible = show;
        _panel.IsHitTestVisible = show;
    }

    private void ReleaseVisual()
    {
        if (_visual == null) return;
        _visual.SendHandlerMessage(PopoverVisualHandler.Stop);
        ElementComposition.SetElementChildVisual(_host, null);
        _visual = null;
    }

    private bool TryCaptureSnapshot(out RenderTargetBitmap? bitmap, out Point origin, out Size size, out double scale)
    {
        bitmap = null;
        origin = default;
        size = _panel.Bounds.Size;
        scale = 1;
        if (size.Width <= 1 || size.Height <= 1) return false;
        var topLevel = TopLevel.GetTopLevel(_host);
        if (topLevel == null) return false;
        if (_panel.TranslatePoint(default, _host) is not { } translated) return false;

        scale = Math.Clamp(topLevel.RenderScaling, 1, 3);
        var pixelWidth = (int)Math.Ceiling(size.Width * scale);
        var pixelHeight = (int)Math.Ceiling(size.Height * scale);
        if (pixelWidth <= 0 || pixelHeight <= 0 || pixelWidth > 4096 || pixelHeight > 4096)
            return false;

        try
        {
            bitmap = new RenderTargetBitmap(new PixelSize(pixelWidth, pixelHeight), new Vector(96 * scale, 96 * scale));
            bitmap.Render(_panel);
            origin = translated;
            return true;
        }
        catch
        {
            bitmap?.Dispose();
            bitmap = null;
            return false;
        }
    }

    private sealed record TransitionTarget(bool Show, int Revision);

    private sealed class PopoverVisualHandler(
        RenderTargetBitmap bitmap,
        Size logicalSize,
        double scale,
        Action<int> complete
#if DEBUG
        , Action frameRendered
#endif
    ) : CompositionCustomVisualHandler
    {
        internal static readonly object Stop = new();
        private double _from;
        private double _to;
        private TimeSpan _start;
        private TimeSpan _duration;
        private int _revision;
        private bool _opening;
        private bool _framePending;
        private bool _stopped;

        private double RawProgress => _duration <= TimeSpan.Zero
            ? 1.0
            : Math.Clamp((CompositionNow - _start) / _duration, 0, 1);

        private double CurrentVisibility
        {
            get
            {
                var p = RawProgress;
                var inv = 1.0 - p;
                var eased = _opening
                    ? 1.0 - inv * inv * inv * inv // Quartic ease-out for crisp spring-like arrival
                    : 1.0 - inv * inv * inv;       // Cubic ease-out for swift dismissal
                return _from + (_to - _from) * eased;
            }
        }

        public override void OnMessage(object message)
        {
            if (ReferenceEquals(message, Stop))
            {
                _stopped = true;
                bitmap.Dispose();
                return;
            }
            if (_stopped || message is not TransitionTarget target) return;

            _from = _revision == 0 ? (target.Show ? 0.0 : 1.0) : CurrentVisibility;
            _to = target.Show ? 1.0 : 0.0;
            _opening = target.Show;
            _start = CompositionNow;
            var baseMs = target.Show ? OpenDurationMs : CloseDurationMs;
            _duration = TimeSpan.FromMilliseconds(baseMs * Math.Max(0.25, Math.Abs(_to - _from)));
            _revision = target.Revision;
            Invalidate();
            RequestFrame();
        }

        private void RequestFrame()
        {
            if (_framePending || _stopped) return;
            _framePending = true;
            RegisterForNextAnimationFrameUpdate();
        }

        public override void OnAnimationFrameUpdate()
        {
            _framePending = false;
            if (_stopped) return;
            Invalidate();
            if (RawProgress < 1.0)
                RequestFrame();
            else
                complete(_revision);
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (_stopped || _revision == 0) return;
#if DEBUG
            frameRendered();
#endif
            var v = Math.Clamp(CurrentVisibility, 0, 1);
            if (v <= 0.001) return;

            var opacity = _opening ? Math.Clamp(v * 1.35, 0, 1) : v;
            var minScale = _opening ? OpenMinScale : CloseMinScale;
            var s = minScale + (1.0 - minScale) * v;
            var offsetY = (1.0 - v) * (_opening ? OpenOffsetY : CloseOffsetY);

            // Anchor at bottom-right so the popover emerges directly out of the bottom-right status bar button.
            var destWidth = logicalSize.Width * s;
            var destHeight = logicalSize.Height * s;
            var destRect = new Rect(
                logicalSize.Width - destWidth,
                logicalSize.Height - destHeight + offsetY,
                destWidth,
                destHeight);

            using (context.PushOpacity(opacity, destRect))
            {
                context.DrawBitmap(
                    bitmap,
                    new Rect(0, 0, logicalSize.Width * scale, logicalSize.Height * scale),
                    destRect);
            }
        }
    }
}
