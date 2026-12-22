using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using MacExplorer.Assets;
using MacExplorer.Models;

namespace MacExplorer.Controls;

/// <summary>
/// Shared renderer for iCloud Drive cloud-only badges and downloading water-wave overlays.
/// Strictly renders icon visuals only — never displays "downloading" text, spinners, or percentages.
/// </summary>
internal static class CloudIconOverlay
{
    private static readonly IBrush LightBadgeFill = new SolidColorBrush(Color.FromArgb(242, 255, 255, 255));
    private static readonly IBrush DarkBadgeFill = new SolidColorBrush(Color.FromArgb(230, 36, 39, 45));
    private static readonly IPen LightBadgeBorder = new Pen(new SolidColorBrush(Color.FromArgb(42, 0, 0, 0)), 0.75);
    private static readonly IPen DarkBadgeBorder = new Pen(new SolidColorBrush(Color.FromArgb(56, 255, 255, 255)), 0.75);
    private static readonly IBrush LightCloudGlyph = new SolidColorBrush(Color.Parse("#0284C7"));
    private static readonly IBrush DarkCloudGlyph = new SolidColorBrush(Color.Parse("#38BDF8"));
    private static readonly IBrush WaveDimOverlay = new SolidColorBrush(Color.FromArgb(32, 0, 0, 0));
    private static readonly IPen WaveCrestPen = new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1.0);
    private static readonly IPen WaveCrestPenCompact = new Pen(new SolidColorBrush(Color.FromArgb(130, 255, 255, 255)), 0.75);
    private static readonly Color DefaultWaveColor = Color.Parse("#0A84FF");
    private static readonly Dictionary<(Color, byte), IBrush> WaveBrushCache = new();

    internal static Color ResolveAccentColor(StyledElement? element)
    {
        if (element != null && element.TryFindResource("AccentBrush", element.ActualThemeVariant, out var resource))
        {
            if (resource is ISolidColorBrush solid) return solid.Color;
            if (resource is Color color) return color;
        }
        return DefaultWaveColor;
    }

    internal static void DrawCloudBadge(
        DrawingContext context,
        Rect iconBounds,
        bool isLarge,
        bool isDark,
        bool avoidBottomRight = false,
        bool avoidTopRight = false)
    {
        if (iconBounds.Width < 10 || iconBounds.Height < 10) return;

        var badgeSize = isLarge ? 16.0 : 10.5;
        var outset = isLarge ? 3.5 : 2.0;

        Rect badge;
        if (avoidTopRight)
            badge = new Rect(iconBounds.Left - outset * 0.5, iconBounds.Bottom - badgeSize + outset, badgeSize, badgeSize);
        else if (avoidBottomRight)
            badge = new Rect(iconBounds.Right - badgeSize + outset, iconBounds.Top - outset * 0.5, badgeSize, badgeSize);
        else
            badge = new Rect(iconBounds.Right - badgeSize + outset, iconBounds.Bottom - badgeSize + outset, badgeSize, badgeSize);

        var radius = badgeSize / 2;
        var fill = isDark ? DarkBadgeFill : LightBadgeFill;
        var border = isDark ? DarkBadgeBorder : LightBadgeBorder;
        context.DrawRectangle(fill, border, badge.Deflate(0.375), radius - 0.375, radius - 0.375);

        var glyphSize = isLarge ? 11.0 : 7.5;
        var scale = glyphSize / 24.0;
        var glyphX = badge.Center.X - glyphSize / 2;
        var glyphY = badge.Center.Y - glyphSize / 2;
        using var transform = context.PushTransform(
            Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(glyphX, glyphY));
        context.DrawGeometry(isDark ? DarkCloudGlyph : LightCloudGlyph, null, MacExplorer.Assets.Icons.CloudFilledGeometry);
    }

    internal static void DrawWaveOverlay(
        DrawingContext context,
        Rect iconBounds,
        double phaseSeconds,
        Color accentColor,
        bool isCompact)
    {
        if (iconBounds.Width < 8 || iconBounds.Height < 8) return;

        var cornerRadius = isCompact
            ? 3.0
            : Math.Clamp(Math.Min(iconBounds.Width, iconBounds.Height) * 0.14, 4.0, 10.0);

        using var clip = context.PushClip(new RoundedRect(iconBounds, cornerRadius));

        // Gentle vertical dimming wash behind the liquid surface keeps icons legible.
        context.DrawRectangle(WaveDimOverlay, null, iconBounds);

        // Breathing water level oscillates smoothly (~35% to ~61%) without claiming fake progress %.
        var levelRatio = 0.48 + 0.13 * Math.Sin(phaseSeconds * 1.15);
        var waterY = iconBounds.Top + iconBounds.Height * (1.0 - levelRatio);

        if (!isCompact)
        {
            var backAmplitude = Math.Clamp(iconBounds.Height * 0.055, 1.8, 4.5);
            var backWave = BuildWaveGeometry(iconBounds, waterY + backAmplitude * 0.35, backAmplitude,
                frequency: Math.PI * 2.0 / Math.Max(14.0, iconBounds.Width * 0.92),
                phase: -phaseSeconds * 0.95 + 1.4,
                segments: 18);
            context.DrawGeometry(GetWaveBrush(accentColor, 72), null, backWave);
        }

        var frontAmplitude = isCompact
            ? Math.Clamp(iconBounds.Height * 0.09, 1.0, 2.0)
            : Math.Clamp(iconBounds.Height * 0.065, 2.2, 5.2);
        var frequency = isCompact
            ? Math.PI * 2.0 / Math.Max(10.0, iconBounds.Width * 1.1)
            : Math.PI * 2.0 / Math.Max(14.0, iconBounds.Width * 0.85);
        var segments = isCompact ? 10 : 20;

        var frontWave = BuildWaveGeometry(iconBounds, waterY, frontAmplitude, frequency, phaseSeconds * 1.65, segments);
        context.DrawGeometry(GetWaveBrush(accentColor, (byte)(isCompact ? 128 : 112)), null, frontWave);

        var crest = BuildCrestGeometry(iconBounds, waterY, frontAmplitude, frequency, phaseSeconds * 1.65, segments);
        context.DrawGeometry(null, isCompact ? WaveCrestPenCompact : WaveCrestPen, crest);
    }

    private static StreamGeometry BuildWaveGeometry(
        Rect bounds, double baseY, double amplitude, double frequency, double phase, int segments)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        ctx.BeginFigure(new Point(bounds.Left, bounds.Bottom), isFilled: true);
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (double)segments;
            var x = bounds.Left + bounds.Width * t;
            var y = baseY + Math.Sin(x * frequency + phase) * amplitude;
            ctx.LineTo(new Point(x, y));
        }
        ctx.LineTo(new Point(bounds.Right, bounds.Bottom));
        ctx.EndFigure(isClosed: true);
        return geometry;
    }

    private static StreamGeometry BuildCrestGeometry(
        Rect bounds, double baseY, double amplitude, double frequency, double phase, int segments)
    {
        var geometry = new StreamGeometry();
        using var ctx = geometry.Open();
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (double)segments;
            var x = bounds.Left + bounds.Width * t;
            var y = baseY + Math.Sin(x * frequency + phase) * amplitude;
            if (i == 0) ctx.BeginFigure(new Point(x, y), isFilled: false);
            else ctx.LineTo(new Point(x, y));
        }
        ctx.EndFigure(isClosed: false);
        return geometry;
    }

    private static IBrush GetWaveBrush(Color color, byte alpha)
    {
        var key = (color, alpha);
        if (WaveBrushCache.TryGetValue(key, out var brush)) return brush;
        if (WaveBrushCache.Count >= 32) WaveBrushCache.Clear();
        brush = new SolidColorBrush(Color.FromArgb(alpha, color.R, color.G, color.B));
        WaveBrushCache[key] = brush;
        return brush;
    }
}

/// <summary>
/// Lightweight overlay control for XAML-templated icon containers (e.g. Gallery filmstrip).
/// Shares the exact rendering logic with <see cref="FastFileList"/> and <see cref="FastColumnList"/>.
/// </summary>
internal sealed class CloudOverlayControl : Control
{
    private FileSystemEntry? _entry;
    private DispatcherTimer? _timer;
    private double _phase;
    private bool _attached;

    public CloudOverlayControl(FileSystemEntry entry)
    {
        IsHitTestVisible = false;
        _entry = entry;
    }

    public FileSystemEntry? Entry
    {
        get => _entry;
        set
        {
            if (ReferenceEquals(_entry, value)) return;
            DetachEntry();
            _entry = value;
            AttachEntry();
            UpdateTimer();
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        AttachEntry();
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        _timer?.Stop();
        DetachEntry();
        base.OnDetachedFromVisualTree(e);
    }

    private void AttachEntry()
    {
        if (_attached && _entry != null)
            _entry.PropertyChanged += OnEntryPropertyChanged;
    }

    private void DetachEntry()
    {
        if (_entry != null)
            _entry.PropertyChanged -= OnEntryPropertyChanged;
    }

    private void OnEntryPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(FileSystemEntry.IsCloudOnly) or nameof(FileSystemEntry.IsCloudDownloading)))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            UpdateTimer();
            InvalidateVisual();
        });
    }

    private void UpdateTimer()
    {
        var shouldRun = _attached && _entry is { IsCloudDownloading: true };
        if (shouldRun)
        {
            _timer ??= CreateTimer();
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            _timer?.Stop();
        }
    }

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            if (!_attached || _entry is not { IsCloudDownloading: true })
            {
                timer.Stop();
                return;
            }
            _phase += 0.033;
            InvalidateVisual();
        };
        return timer;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var entry = _entry;
        if (entry == null || (!entry.IsCloudOnly && !entry.IsCloudDownloading)) return;

        var bounds = new Rect(Bounds.Size);
        if (bounds.Width < 10 || bounds.Height < 10) return;

        if (entry.IsCloudDownloading)
        {
            CloudIconOverlay.DrawWaveOverlay(
                context,
                bounds,
                _phase,
                CloudIconOverlay.ResolveAccentColor(this),
                isCompact: Math.Min(bounds.Width, bounds.Height) < 28);
        }
        else if (entry.IsCloudOnly)
        {
            CloudIconOverlay.DrawCloudBadge(
                context,
                bounds,
                isLarge: Math.Min(bounds.Width, bounds.Height) >= 36,
                isDark: ActualThemeVariant == ThemeVariant.Dark);
        }
    }
}
