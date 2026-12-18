using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

/// <summary>Draws a shared theme texture in window coordinates, or blurs it on the GPU when frosted.</summary>
public class BackgroundThemeSurface : Control
{
    internal const double FrostedBlurRadius = 10d;

    public static readonly StyledProperty<bool> FrostedProperty =
        AvaloniaProperty.Register<BackgroundThemeSurface, bool>(nameof(Frosted));
    public bool Frosted { get => GetValue(FrostedProperty); set => SetValue(FrostedProperty, value); }
    private WindowBackgroundTheme? _renderer;
    private TopLevel? _window;
    protected bool IsThemeActive => _renderer?.IsActive == true;

    static BackgroundThemeSurface()
    {
        AffectsRender<BackgroundThemeSurface>(FrostedProperty);
        FrostedProperty.Changed.AddClassHandler<BackgroundThemeSurface>((surface, _) => surface.SyncBackdropEffect());
    }

    public BackgroundThemeSurface() => IsHitTestVisible = false;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _window = TopLevel.GetTopLevel(this);
        _renderer = WindowBackgroundTheme.GetController(this);
        if (_renderer != null) _renderer.FrameChanged += OnFrameChanged;
        if (_window != null) _window.SizeChanged += OnWindowSizeChanged;
        ActualThemeVariantChanged += OnThemeVariantChanged;
        SyncBackdropEffect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_renderer != null) _renderer.FrameChanged -= OnFrameChanged;
        if (_window != null) _window.SizeChanged -= OnWindowSizeChanged;
        ActualThemeVariantChanged -= OnThemeVariantChanged;
        _renderer = null; _window = null;
        SyncBackdropEffect();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnFrameChanged()
    {
        SyncBackdropEffect();
        InvalidateVisual();
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e) => InvalidateVisual();
    private void OnThemeVariantChanged(object? sender, EventArgs e) => InvalidateVisual();

    private void SyncBackdropEffect()
    {
        if (Frosted && IsThemeActive)
        {
            ClipToBounds = true;
            BackdropEffectBoundsSource = BackdropEffectBoundsSource.Layout;
            if (BackdropEffect is not BlurEffect existing || !existing.Radius.Equals(FrostedBlurRadius))
                BackdropEffect = new BlurEffect { Radius = FrostedBlurRadius };
        }
        else if (BackdropEffect != null)
        {
            BackdropEffect = null;
        }
    }

    public override void Render(DrawingContext context)
    {
        if (Frosted) return;
        RenderTheme(context);
    }

    protected bool RenderTheme(DrawingContext context, Rect? clipBounds = null)
    {
        if (_renderer is not { IsActive: true, Frame: { } frame } || _window == null) return false;
        var image = frame.Image;
        if (image == null || this.TranslatePoint(default, _window) is not { } offset) return false;
        var windowSize = _window.ClientSize;
        if (windowSize.Width <= 0 || windowSize.Height <= 0) return false;
        using (context.PushClip(clipBounds ?? new Rect(Bounds.Size)))
        using (context.PushTransform(Matrix.CreateTranslation(-offset.X, -offset.Y)))
        {
            context.DrawImage(image, new Rect(windowSize));
        }
        return true;
    }

    internal static Rect CalculateImageRect(Size image, Size window)
        => BackgroundThemeComposition.CalculateImageRect(image, window);
}
