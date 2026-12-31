using System;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Smooth pill progress bar with CSS width transition and indeterminate shimmer animation.
/// </summary>
public sealed class AwAnimatedProgressBar : global::AwAUI.UI.Component
{
    public double Value { get; set; }
    public bool IsIndeterminate { get; set; }
    public float Height { get; set; } = 5f;
    public bool IsWarning { get; set; }
    public string? FillColor { get; set; }
    public string? TrackColor { get; set; }
    public string? InlineStyle { get; set; }

    protected override global::AwAUI.UI.Node Build()
    {
        var h = Math.Max(2f, Height);
        var trackBg = string.IsNullOrEmpty(TrackColor) ? "" : $"background:{TrackColor};";
        var extra = string.IsNullOrEmpty(InlineStyle) ? "" : InlineStyle;
        var track = new global::AwAUI.UI.Div
        {
            Class = "aw-progress-bar",
            Style = $"height:{h:0.#}px;{trackBg}{extra}"
        };

        if (IsIndeterminate)
        {
            var shimmer = new global::AwAUI.UI.Div { Class = "aw-progress-indeterminate" };
            if (!string.IsNullOrEmpty(FillColor))
                shimmer.Style = $"background:linear-gradient(90deg, transparent 0%, {FillColor} 50%, transparent 100%);";
            track.Children.Add(shimmer);
        }
        else
        {
            var pct = Math.Clamp(Value, 0.0, 1.0) * 100.0;
            var fillBg = string.IsNullOrEmpty(FillColor) ? "" : $"background:{FillColor};";
            track.Children.Add(new global::AwAUI.UI.Div
            {
                Class = IsWarning ? "aw-progress-fill warn" : "aw-progress-fill",
                Style = $"width:{pct:0.##}%;{fillBg}"
            });
        }

        return track;
    }
}

/// <summary>
/// GPU-drawn progress ring with #3778F5 → #13AFC4 (Light) / #54D6E6 (Dark) gradient sweep.
/// Uses exact cubic-bezier circular arcs on AwAUI DrawingSurface.
/// </summary>
public sealed class AwAnimatedProgressRing : global::AwAUI.UI.Component
{
    public double Value { get; set; }
    public bool IsIndeterminate { get; set; }
    public float Size { get; set; } = 24f;
    public float StrokeWidth { get; set; } = 2.5f;
    public string? InlineStyle { get; set; }

    private int _paintVersion;
    private readonly Action<bool> _themeHandler;

    public AwAnimatedProgressRing()
    {
        _themeHandler = _ =>
        {
            _paintVersion++;
            Invalidate();
        };
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeHandler;
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeHandler;
        base.OnUnmount();
    }

    protected override global::AwAUI.UI.Node Build()
    {
        var size = Math.Max(10f, Size);
        var strokeW = Math.Clamp(StrokeWidth, 1f, size * 0.35f);
        var value = Math.Clamp(Value, 0.0, 1.0);
        var indeterminate = IsIndeterminate;
        var extra = string.IsNullOrEmpty(InlineStyle) ? "" : InlineStyle;

        return new global::AwAUI.UI.DrawingSurface
        {
            Width = size,
            Height = size,
            Style = $"width:{size:0.#}px;height:{size:0.#}px;flex-shrink:0;{extra}",
            ClipToBounds = false,
            AlwaysRepaint = indeterminate && !MotionHelpers.PrefersReducedMotion,
            PaintVersion = _paintVersion,
            Draw = ctx => PaintRing(ctx, strokeW, value, indeterminate)
        };
    }

    private static void PaintRing(
        global::AwAUI.UI.DrawingSurfacePaintContext ctx,
        float strokeW,
        double value,
        bool indeterminate)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        var dim = Math.Min(box.Width, box.Height);
        if (dim <= 2f)
            return;

        var cx = box.Width * 0.5f;
        var cy = box.Height * 0.5f;
        var radius = Math.Max(1f, (dim - strokeW) * 0.5f);
        var center = new global::AwAUI.Point(cx, cy);
        var dark = ThemeStylesheet.IsDark;

        // Track circle (SliderRailBrush)
        var trackColor = dark
            ? global::AwAUI.Color.FromRgb(69, 75, 86)    // #454B56
            : global::AwAUI.Color.FromRgb(233, 233, 235); // #E9E9EB
        var trackStroke = new global::AwAUI.Graphics.Stroke(strokeW, global::AwAUI.Graphics.StrokeCap.Round);
        var trackPath = BuildArcPath(center, radius, 0f, MathF.PI * 2f, close: true);
        dc.StrokePath(trackPath, trackColor, trackStroke);

        float startAngle;
        float sweepAngle;
        if (indeterminate)
        {
            var t = MotionHelpers.PrefersReducedMotion
                ? 0f
                : (Environment.TickCount64 % 1100L) / 1100f;
            startAngle = -MathF.PI * 0.5f + t * MathF.PI * 2f;
            sweepAngle = MathF.PI * 1.45f;
        }
        else
        {
            if (value <= 0.001)
                return;
            startAngle = -MathF.PI * 0.5f;
            sweepAngle = (float)(Math.Clamp(value, 0.0, 1.0) * Math.PI * 2.0);
        }

        var arcPath = BuildArcPath(center, radius, startAngle, sweepAngle, close: sweepAngle >= MathF.PI * 1.999f);
        var startColor = global::AwAUI.Color.FromRgb(55, 120, 245); // SliderFillBrush #3778F5
        var endColor = dark
            ? global::AwAUI.Color.FromRgb(84, 214, 230)  // Dark ProgressRingEndBrush #54D6E6
            : global::AwAUI.Color.FromRgb(19, 175, 196); // Light ProgressRingEndBrush #13AFC4

        var stops = new global::AwAUI.Graphics.GradientStop[]
        {
            new(0f, startColor),
            new(1f, endColor)
        };
        var gradient = new global::AwAUI.Graphics.LinearGradientBrush(
            new global::AwAUI.Point(cx - radius, cy - radius),
            new global::AwAUI.Point(cx + radius, cy + radius),
            (ReadOnlySpan<global::AwAUI.Graphics.GradientStop>)stops);
        var paint = new global::AwAUI.Graphics.Paint(gradient);
        dc.StrokePath(arcPath, paint, trackStroke);
    }

    private static global::AwAUI.Graphics.VectorPath BuildArcPath(
        global::AwAUI.Point center,
        float radius,
        float startAngle,
        float sweepAngle,
        bool close)
    {
        var pb = new global::AwAUI.Graphics.PathBuilder();
        var clampedSweep = Math.Clamp(sweepAngle, -MathF.PI * 2f, MathF.PI * 2f);
        var segments = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(clampedSweep) / (MathF.PI * 0.5f)));
        var step = clampedSweep / segments;
        var k = (4f / 3f) * MathF.Tan(step * 0.25f);

        var a0 = startAngle;
        var p0 = new global::AwAUI.Point(
            center.X + radius * MathF.Cos(a0),
            center.Y + radius * MathF.Sin(a0));
        pb.MoveTo(p0);

        for (var i = 0; i < segments; i++)
        {
            var a1 = a0 + step;
            var cos0 = MathF.Cos(a0);
            var sin0 = MathF.Sin(a0);
            var cos1 = MathF.Cos(a1);
            var sin1 = MathF.Sin(a1);

            var c1 = new global::AwAUI.Point(
                center.X + radius * (cos0 - k * sin0),
                center.Y + radius * (sin0 + k * cos0));
            var c2 = new global::AwAUI.Point(
                center.X + radius * (cos1 + k * sin1),
                center.Y + radius * (sin1 - k * cos1));
            var p1 = new global::AwAUI.Point(
                center.X + radius * cos1,
                center.Y + radius * sin1);

            pb.CubicTo(c1, c2, p1);
            a0 = a1;
        }

        if (close)
            pb.Close();

        return pb.ToPath();
    }
}
