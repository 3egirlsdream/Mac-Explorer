using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace MacExplorer.Controls;

// Kept beside the glass surface so the backdrop provider can capture it.
public sealed class SidebarBackdrop : BackgroundThemeSurface
{
    public bool UseWindowCoordinates { get; set; }
    private Bitmap? _bitmap;
    private bool _darkKey;

    public SidebarBackdrop() => ActualThemeVariantChanged += (_, _) => InvalidateVisual();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == BoundsProperty || change.Property == IsVisibleProperty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (RenderTheme(context))
        {
            ReleaseBitmap(invalidate: false);
            return;
        }
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        if (_bitmap == null || dark != _darkKey)
        {
            // Keep one tiny smooth radial texture throughout expansion; drawing stretches it cleanly.
            var bitmap = SidebarAppearance.CreateBackdropBitmap(dark);
            var old = _bitmap;
            _bitmap = bitmap;
            _darkKey = dark;
            if (old != null)
            {
                if (this.IsAttachedToVisualTree())
                    Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background);
                else
                    old.Dispose();
            }
        }
        if (UseWindowCoordinates && TopLevel.GetTopLevel(this) is { } window && this.TranslatePoint(default, window) is { } offset)
        {
            using (context.PushClip(new Rect(Bounds.Size)))
                context.DrawImage(_bitmap, new Rect(-offset.X, -offset.Y, window.Bounds.Width, window.Bounds.Height));
        }
        else context.DrawImage(_bitmap, new Rect(Bounds.Size));
    }

    internal void ReleaseBitmap(bool invalidate = true)
    {
        var bitmap = Interlocked.Exchange(ref _bitmap, null);
        _darkKey = false;
        if (bitmap == null)
            return;

        if (this.IsAttachedToVisualTree())
        {
            if (invalidate)
                InvalidateVisual();
            // Dispose after the render pass drops any scene-graph reference to the previous bitmap.
            Dispatcher.UIThread.Post(bitmap.Dispose, DispatcherPriority.Background);
        }
        else
        {
            bitmap.Dispose();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseBitmap();
    }
}
