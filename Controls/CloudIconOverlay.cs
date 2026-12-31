using System;
using System.ComponentModel;
using System.Numerics;
using System.Threading;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using MacExplorer.Assets;
using MacExplorer.Models;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// 1:1 AwAUI port of <c>Controls/CloudIconOverlay.cs</c>:
/// shared renderer for iCloud Drive cloud-only badges and downloading water-wave overlays.
/// Strictly renders icon visuals only — never displays "downloading" text, spinners, or percentages.
/// </summary>
public static class CloudIconOverlay
{
    private static readonly Color LightBadgeFill = Color.FromRgba(255, 255, 255, 242);
    private static readonly Color DarkBadgeFill = Color.FromRgba(36, 39, 45, 230);
    private static readonly Color LightBadgeBorderColor = Color.FromRgba(0, 0, 0, 42);
    private static readonly Color DarkBadgeBorderColor = Color.FromRgba(255, 255, 255, 56);
    private static readonly Stroke BadgeBorderStroke = new(0.75f);
    private static readonly Color LightCloudGlyph = Color.FromRgb(0x02, 0x84, 0xC7);
    private static readonly Color DarkCloudGlyph = Color.FromRgb(0x38, 0xBD, 0xF8);
    private static readonly Color WaveDimOverlay = Color.FromRgba(0, 0, 0, 32);
    private static readonly Color WaveCrestColor = Color.FromRgba(255, 255, 255, 145);
    private static readonly Color WaveCrestColorCompact = Color.FromRgba(255, 255, 255, 130);
    private static readonly Stroke WaveCrestStroke = new(1.0f);
    private static readonly Stroke WaveCrestStrokeCompact = new(0.75f);
    private static readonly Color DefaultAccentLight = Color.FromRgb(0x0A, 0x84, 0xFF);
    private static readonly Color DefaultAccentDark = Color.FromRgb(0x65, 0xAD, 0xFF);

    public static Color ResolveAccentColor(bool isDark)
        => isDark ? DefaultAccentDark : DefaultAccentLight;

    public static void DrawCloudBadge(
        DrawingContext dc,
        Rect iconBounds,
        bool isLarge,
        bool isDark,
        bool avoidBottomRight = false,
        bool avoidTopRight = false)
    {
        if (iconBounds.Width < 10f || iconBounds.Height < 10f) return;

        var badgeSize = isLarge ? 16f : 10.5f;
        var outset = isLarge ? 3.5f : 2f;

        Rect badge;
        if (avoidTopRight)
            badge = new Rect(iconBounds.X - outset * 0.5f, iconBounds.Bottom - badgeSize + outset, badgeSize, badgeSize);
        else if (avoidBottomRight)
            badge = new Rect(iconBounds.Right - badgeSize + outset, iconBounds.Y - outset * 0.5f, badgeSize, badgeSize);
        else
            badge = new Rect(iconBounds.Right - badgeSize + outset, iconBounds.Bottom - badgeSize + outset, badgeSize, badgeSize);

        var deflated = new Rect(
            badge.X + 0.375f,
            badge.Y + 0.375f,
            MathF.Max(0f, badge.Width - 0.75f),
            MathF.Max(0f, badge.Height - 0.75f));
        var radius = MathF.Max(0f, badgeSize * 0.5f - 0.375f);
        var rr = new RoundRect(deflated, radius);

        dc.FillRoundRect(in rr, isDark ? DarkBadgeFill : LightBadgeFill);
        dc.StrokeRoundRect(in rr, isDark ? DarkBadgeBorderColor : LightBadgeBorderColor, BadgeBorderStroke);

        var glyphSize = isLarge ? 11f : 7.5f;
        var scale = glyphSize / 24f;
        var cx = badge.X + badge.Width * 0.5f;
        var cy = badge.Y + badge.Height * 0.5f;
        var cloudPath = FluentIcon.GetVectorPath(MacExplorer.Assets.Icons.CloudFilled);

        dc.Save();
        dc.Translate(cx, cy);
        var mat = Matrix3x2.CreateScale(scale);
        dc.Transform(in mat);
        dc.Translate(-12f, -12f);
        dc.FillPath(cloudPath, new Paint(isDark ? DarkCloudGlyph : LightCloudGlyph));
        dc.Restore();
    }

    public static void DrawWaveOverlay(
        DrawingContext dc,
        Rect iconBounds,
        float phaseSeconds,
        Color accentColor,
        bool isCompact)
    {
        if (iconBounds.Width < 8f || iconBounds.Height < 8f) return;

        var cornerRadius = isCompact
            ? 3f
            : Math.Clamp(MathF.Min(iconBounds.Width, iconBounds.Height) * 0.14f, 4f, 10f);
        var clipRr = new RoundRect(iconBounds, cornerRadius);

        dc.Save();
        dc.ClipRoundRect(in clipRr, true);
        try
        {
            // Gentle vertical dimming wash behind the liquid surface keeps icons legible.
            dc.FillRect(iconBounds, WaveDimOverlay);

            // Breathing water level oscillates smoothly (~35% to ~61%) without claiming fake progress %.
            var levelRatio = 0.48f + 0.13f * MathF.Sin(phaseSeconds * 1.15f);
            var waterY = iconBounds.Y + iconBounds.Height * (1f - levelRatio);

            if (!isCompact)
            {
                var backAmplitude = Math.Clamp(iconBounds.Height * 0.055f, 1.8f, 4.5f);
                var backWave = BuildWavePath(
                    iconBounds,
                    waterY + backAmplitude * 0.35f,
                    backAmplitude,
                    frequency: MathF.PI * 2f / MathF.Max(14f, iconBounds.Width * 0.92f),
                    phase: -phaseSeconds * 0.95f + 1.4f,
                    segments: 18);
                dc.FillPath(backWave, new Paint(WithAlphaByte(accentColor, 72)));
            }

            var frontAmplitude = isCompact
                ? Math.Clamp(iconBounds.Height * 0.09f, 1.0f, 2.0f)
                : Math.Clamp(iconBounds.Height * 0.065f, 2.2f, 5.2f);
            var frequency = isCompact
                ? MathF.PI * 2f / MathF.Max(10f, iconBounds.Width * 1.1f)
                : MathF.PI * 2f / MathF.Max(14f, iconBounds.Width * 0.85f);
            var segments = isCompact ? 10 : 20;

            var frontWave = BuildWavePath(iconBounds, waterY, frontAmplitude, frequency, phaseSeconds * 1.65f, segments);
            dc.FillPath(frontWave, new Paint(WithAlphaByte(accentColor, isCompact ? (byte)128 : (byte)112)));

            var crest = BuildCrestPath(iconBounds, waterY, frontAmplitude, frequency, phaseSeconds * 1.65f, segments);
            dc.StrokePath(crest, isCompact ? WaveCrestColorCompact : WaveCrestColor, isCompact ? WaveCrestStrokeCompact : WaveCrestStroke);
        }
        finally
        {
            dc.Restore();
        }
    }

    private static VectorPath BuildWavePath(
        Rect bounds, float baseY, float amplitude, float frequency, float phase, int segments)
    {
        var pb = new PathBuilder();
        pb.MoveTo(new Point(bounds.X, bounds.Bottom));
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (float)segments;
            var x = bounds.X + bounds.Width * t;
            var y = baseY + MathF.Sin(x * frequency + phase) * amplitude;
            pb.LineTo(new Point(x, y));
        }
        pb.LineTo(new Point(bounds.Right, bounds.Bottom));
        pb.Close();
        return pb.ToPath();
    }

    private static VectorPath BuildCrestPath(
        Rect bounds, float baseY, float amplitude, float frequency, float phase, int segments)
    {
        var pb = new PathBuilder();
        for (var i = 0; i <= segments; i++)
        {
            var t = i / (float)segments;
            var x = bounds.X + bounds.Width * t;
            var y = baseY + MathF.Sin(x * frequency + phase) * amplitude;
            if (i == 0) pb.MoveTo(new Point(x, y));
            else pb.LineTo(new Point(x, y));
        }
        return pb.ToPath();
    }

    private static Color WithAlphaByte(Color color, byte alpha)
        => new(color.R, color.G, color.B, alpha / 255f);
}

/// <summary>
/// Lightweight overlay component for icon containers (e.g. Gallery filmstrip &amp; placeholder stage).
/// Mirrors legacy <c>CloudOverlayControl</c>: observes <see cref="FileSystemEntry.IsCloudOnly"/>
/// and <see cref="FileSystemEntry.IsCloudDownloading"/>, runs a 30fps wave timer only while downloading,
/// and delegates directly to <see cref="CloudIconOverlay"/>.
/// </summary>
public sealed class CloudOverlaySurface : global::AwAUI.UI.Component
{
    public FileSystemEntry? Entry { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }
    public string? InlineStyle { get; set; }

    private FileSystemEntry? _observedEntry;
    private Timer? _waveTimer;
    private readonly object _timerLock = new();
    private float _phase;
    private int _paintVersion;
    private bool _disposed;

    internal float CurrentPhaseForTest => _phase;
    internal bool IsWaveTimerActiveForTest
    {
        get { lock (_timerLock) return _waveTimer != null; }
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is CloudOverlaySurface;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not CloudOverlaySurface next) return;
        var entryChanged = !ReferenceEquals(Entry, next.Entry);
        Entry = next.Entry;
        Width = next.Width;
        Height = next.Height;
        InlineStyle = next.InlineStyle;
        if (IsMounted && entryChanged)
        {
            SyncObservedEntry();
            SyncWaveTimer();
            _paintVersion++;
            Invalidate();
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        _disposed = false;
        SyncObservedEntry();
        SyncWaveTimer();
    }

    protected override void OnUnmount()
    {
        _disposed = true;
        StopWaveTimer();
        DetachEntry();
        base.OnUnmount();
    }

    private void SyncObservedEntry()
    {
        if (ReferenceEquals(_observedEntry, Entry)) return;
        DetachEntry();
        _observedEntry = Entry;
        if (_observedEntry != null)
            _observedEntry.PropertyChanged += OnEntryPropertyChanged;
    }

    private void DetachEntry()
    {
        if (_observedEntry != null)
        {
            _observedEntry.PropertyChanged -= OnEntryPropertyChanged;
            _observedEntry = null;
        }
    }

    private void OnEntryPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(FileSystemEntry.IsCloudOnly) or nameof(FileSystemEntry.IsCloudDownloading)))
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !IsMounted) return;
            SyncWaveTimer();
            _paintVersion++;
            Invalidate();
        });
    }

    private void SyncWaveTimer()
    {
        var shouldRun = !_disposed && IsMounted && Entry is { IsCloudDownloading: true };
        if (shouldRun)
        {
            lock (_timerLock)
            {
                if (_waveTimer != null) return;
                _waveTimer = new Timer(_ =>
                {
                    if (_disposed) return;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed || !IsMounted || Entry is not { IsCloudDownloading: true })
                        {
                            StopWaveTimer();
                            return;
                        }
                        _phase += 0.033f;
                        _paintVersion++;
                        Invalidate();
                    });
                }, null, 33, 33);
            }
        }
        else
        {
            StopWaveTimer();
        }
    }

    private void StopWaveTimer()
    {
        Timer? t;
        lock (_timerLock)
        {
            t = _waveTimer;
            _waveTimer = null;
        }
        t?.Dispose();
    }

    protected override Node Build()
    {
        var entry = Entry;
        if (entry == null || (!entry.IsCloudOnly && !entry.IsCloudDownloading))
            return new Div { Style = "display:none;pointer-events:none;" };

        var sizeStyle = Width > 0 && Height > 0
            ? $"width:{Width:0.#}px;height:{Height:0.#}px;"
            : "inset:0;";
        var extra = string.IsNullOrEmpty(InlineStyle) ? "" : InlineStyle;

        return new DrawingSurface
        {
            Style = $"position:absolute;{sizeStyle}pointer-events:none;z-index:5;{extra}",
            ClipToBounds = false,
            AlwaysRepaint = false,
            PaintVersion = _paintVersion,
            Draw = ctx =>
            {
                var current = Entry;
                if (current == null || (!current.IsCloudOnly && !current.IsCloudDownloading)) return;
                var box = ctx.ContentBox;
                var bounds = new Rect(0f, 0f, box.Width, box.Height);
                if (bounds.Width < 10f || bounds.Height < 10f) return;

                var dark = ThemeStylesheet.IsDark;
                if (current.IsCloudDownloading)
                {
                    CloudIconOverlay.DrawWaveOverlay(
                        ctx.DrawingContext,
                        bounds,
                        _phase,
                        CloudIconOverlay.ResolveAccentColor(dark),
                        isCompact: MathF.Min(bounds.Width, bounds.Height) < 28f);
                }
                else if (current.IsCloudOnly)
                {
                    CloudIconOverlay.DrawCloudBadge(
                        ctx.DrawingContext,
                        bounds,
                        isLarge: MathF.Min(bounds.Width, bounds.Height) >= 36f,
                        isDark: dark);
                }
            }
        };
    }
}
