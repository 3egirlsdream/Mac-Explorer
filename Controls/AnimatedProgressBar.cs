using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Skia;
using Avalonia.VisualTree;
using SkiaSharp;

namespace MacExplorer.Controls;

/// <summary>A decorative horizontal capsule progress bar rendered on the compositor thread. Its containing button owns input and accessibility.</summary>
public sealed class AnimatedProgressBar : Control
{
    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, double>(nameof(Value), coerce: (_, value) =>
            double.IsFinite(value) ? Math.Clamp(value, 0, 100) : 0);
    public static readonly StyledProperty<bool> IsIndeterminateProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, bool>(nameof(IsIndeterminate));
    public static readonly StyledProperty<bool> IsAnimatingProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, bool>(nameof(IsAnimating));
    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, IBrush?>(nameof(TrackBrush), Brushes.LightGray);
    public static readonly StyledProperty<IBrush?> StartBrushProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, IBrush?>(nameof(StartBrush), Brushes.DodgerBlue);
    public static readonly StyledProperty<IBrush?> EndBrushProperty =
        AvaloniaProperty.Register<AnimatedProgressBar, IBrush?>(nameof(EndBrush), Brushes.DarkTurquoise);

    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public bool IsIndeterminate { get => GetValue(IsIndeterminateProperty); set => SetValue(IsIndeterminateProperty, value); }
    public new bool IsAnimating { get => GetValue(IsAnimatingProperty); set => SetValue(IsAnimatingProperty, value); }
    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public IBrush? StartBrush { get => GetValue(StartBrushProperty); set => SetValue(StartBrushProperty, value); }
    public IBrush? EndBrush { get => GetValue(EndBrushProperty); set => SetValue(EndBrushProperty, value); }

    private CompositionCustomVisual? _visual;
    private Window? _window;
    private readonly List<Visual> _visibilityAncestors = [];
    private readonly RenderDiagnostics _diagnostics = new();
    private bool _closed;

    internal int AnimationFrameCount => Volatile.Read(ref _diagnostics.Frames);
    internal bool RenderResourcesReleased => Volatile.Read(ref _diagnostics.Released);
    internal bool IsAnimationActive => _visual != null && IsAnimating && CanRender;

    private bool CanRender => !_closed && IsEffectivelyVisible && Bounds.Width > 0 && Bounds.Height > 0
        && _visibilityAncestors.All(ancestor => ancestor.IsVisible)
        && (_window == null || (_window.IsVisible && _window.WindowState != WindowState.Minimized));

    public AnimatedProgressBar()
    {
        IsHitTestVisible = false;
    }

    protected override Size MeasureOverride(Size availableSize) => new(72, 5);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _closed = false;
        foreach (var ancestor in this.GetVisualAncestors())
        {
            _visibilityAncestors.Add(ancestor);
            ancestor.PropertyChanged += OnAncestorPropertyChanged;
        }
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window != null)
        {
            _window.PropertyChanged += OnWindowPropertyChanged;
            _window.Closed += OnWindowClosed;
        }
        if (ElementComposition.GetElementVisual(this) is { } parent)
        {
            _visual = parent.Compositor.CreateCustomVisual(new BarVisualHandler(_diagnostics));
            ElementComposition.SetElementChildVisual(this, _visual);
            SendSnapshot();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseVisual();
        DetachObservers();
        base.OnDetachedFromVisualTree(e);
    }

    private void DetachObservers()
    {
        foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors.Clear();
        if (_window != null)
        {
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window.Closed -= OnWindowClosed;
            _window = null;
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _closed = true;
        ReleaseVisual();
        DetachObservers();
    }

    private void ReleaseVisual()
    {
        _visual?.SendHandlerMessage(BarVisualHandler.Stop);
        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty) SendSnapshot();
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) SendSnapshot();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == IsIndeterminateProperty
            || change.Property == IsAnimatingProperty || change.Property == TrackBrushProperty
            || change.Property == StartBrushProperty || change.Property == EndBrushProperty
            || change.Property == BoundsProperty || change.Property == IsVisibleProperty)
            SendSnapshot();
    }

    private void SendSnapshot()
    {
        if (_visual == null) return;
        _visual.Size = new Vector(Bounds.Width, Bounds.Height);
        _visual.SendHandlerMessage(new BarSnapshot(Value, IsIndeterminate, IsAnimating, CanRender,
            BrushColor(TrackBrush), BrushColor(StartBrush), BrushColor(EndBrush)));
    }

    private static SKColor BrushColor(IBrush? brush)
    {
        if (brush is not ISolidColorBrush solid) return SKColors.Transparent;
        var color = solid.Color;
        return new(color.R, color.G, color.B, (byte)Math.Round(color.A * solid.Opacity));
    }

    private sealed record BarSnapshot(double Value, bool Indeterminate, bool Animate, bool Visible,
        SKColor Track, SKColor Start, SKColor End);

    private sealed class RenderDiagnostics
    {
        public int Frames;
        public bool Released = true;
    }

    private sealed class BarVisualHandler(RenderDiagnostics diagnostics) : CompositionCustomVisualHandler
    {
        internal static readonly object Stop = new();
        private const double ValueTransitionSeconds = 0.12;
        private const double FlowSpeedDipPerSecond = 44.0;
        private const double IndeterminateCycleSeconds = 1.15;

        private BarSnapshot? _state;
        private SKPaint? _track;
        private SKPaint? _fill;
        private SKShader? _gradient;
        private (float CycleWidth, SKColor Start, SKColor End)? _gradientKey;
        private double _from, _target, _transitionStart, _phase, _indeterminatePhase, _lastFrame;
        private bool _framePending, _disposed;

        private double CurrentValue(double now)
        {
            var t = Math.Clamp((now - _transitionStart) / ValueTransitionSeconds, 0, 1);
            return _from + (_target - _from) * (1 - Math.Pow(1 - t, 3));
        }

        public override void OnMessage(object message)
        {
            if (ReferenceEquals(message, Stop))
            {
                _disposed = true;
                _state = null;
                _fill?.Dispose(); _fill = null;
                _track?.Dispose(); _track = null;
                _gradient?.Dispose(); _gradient = null;
                Volatile.Write(ref diagnostics.Released, true);
                return;
            }
            if (_disposed || message is not BarSnapshot next) return;
            Volatile.Write(ref diagnostics.Released, false);
            var now = CompositionNow.TotalSeconds;
            if (_state == null || !next.Visible || (!next.Animate && next.Value != 100)
                || _state.Indeterminate != next.Indeterminate)
            {
                _from = _target = next.Value;
            }
            else if (next.Value != _target)
            {
                _from = CurrentValue(now);
                _target = next.Value;
                _transitionStart = now;
            }
            if (_state?.Animate != next.Animate || _state?.Visible != next.Visible)
                _lastFrame = now;
            _state = next;
            Invalidate();
            RequestFrame();
        }

        private void RequestFrame()
        {
            if (_framePending || !NeedsFrame()) return;
            _framePending = true;
            RegisterForNextAnimationFrameUpdate();
        }

        private bool NeedsFrame() => !_disposed && _state is { Visible: true } state
            && (state.Animate || (_from != _target && CompositionNow.TotalSeconds < _transitionStart + ValueTransitionSeconds));

        public override void OnAnimationFrameUpdate()
        {
            _framePending = false;
            if (!NeedsFrame())
            {
                if (!_disposed && _state is { Visible: true }) Invalidate();
                return;
            }
            Interlocked.Increment(ref diagnostics.Frames);
            var now = CompositionNow.TotalSeconds;
            var dt = Math.Max(0, now - _lastFrame);
            if (_state!.Animate)
            {
                _phase = (_phase + dt * FlowSpeedDipPerSecond) % Math.Max(48.0, EffectiveSize.X);
                _indeterminatePhase = (_indeterminatePhase + dt / IndeterminateCycleSeconds) % 1.0;
            }
            _lastFrame = now;
            Invalidate();
            RequestFrame();
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (_disposed || _state is not { Visible: true } state) return;
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (feature == null) return;
            using var lease = feature.Lease();
            var canvas = lease.SkCanvas;
            var width = (float)EffectiveSize.X;
            var height = (float)EffectiveSize.Y;
            if (width <= 0 || height <= 0) return;

            var radius = height / 2f;
            var trackRect = new SKRect(0, 0, width, height);
            using var trackRoundRect = new SKRoundRect(trackRect, radius, radius);

            _track ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            _fill ??= new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
            _track.Color = state.Track;
            canvas.DrawRoundRect(trackRoundRect, _track);

            float fillLeft;
            float fillRight;
            if (state.Indeterminate)
            {
                var segmentWidth = Math.Max(height * 2.5f, width * 0.38f);
                var travel = width + segmentWidth;
                var eased = (float)(0.5 - 0.5 * Math.Cos(_indeterminatePhase * Math.PI * 2.0));
                var progress = (float)_indeterminatePhase;
                // Smooth forward glide with gentle acceleration/deceleration.
                var t = 0.72f * progress + 0.28f * (progress < 0.5f ? eased * 0.5f : 0.5f + (1f - eased) * 0.5f);
                fillLeft = -segmentWidth + travel * t;
                fillRight = fillLeft + segmentWidth;
            }
            else
            {
                var value = CurrentValue(CompositionNow.TotalSeconds);
                if (value <= 0) return;
                fillLeft = 0;
                fillRight = Math.Clamp((float)(width * (value / 100.0)), Math.Min(width, height), width);
            }

            if (fillRight <= fillLeft) return;

            var cycleWidth = Math.Max(48f, width);
            if (state.Start == state.End)
            {
                _fill.Shader = null;
                _fill.Color = state.Start;
            }
            else
            {
                var key = (cycleWidth, state.Start, state.End);
                if (_gradientKey != key || _gradient == null)
                {
                    _fill.Shader = null;
                    _gradient?.Dispose();
                    _gradient = SKShader.CreateLinearGradient(
                        new SKPoint(0, 0),
                        new SKPoint(cycleWidth, 0),
                        [state.Start, state.End, state.Start],
                        [0f, 0.5f, 1f],
                        SKShaderTileMode.Repeat);
                    _gradientKey = key;
                }
                _fill.Shader = _gradient;
            }

            var fillRect = new SKRect(fillLeft, 0, fillRight, height);
            using var fillRoundRect = new SKRoundRect(fillRect, radius, radius);

            canvas.Save();
            try
            {
                canvas.ClipRoundRect(trackRoundRect, antialias: true);
                if (state.Start != state.End && state.Animate)
                {
                    canvas.ClipRoundRect(fillRoundRect, antialias: true);
                    var shift = (float)(_phase % cycleWidth);
                    canvas.Translate(shift, 0);
                    canvas.DrawRect(new SKRect(fillLeft - shift, 0, fillRight - shift, height), _fill);
                }
                else
                {
                    canvas.DrawRoundRect(fillRoundRect, _fill);
                }
            }
            finally
            {
                canvas.Restore();
            }
        }
    }
}
