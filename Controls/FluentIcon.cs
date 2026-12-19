using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace MacExplorer.Controls;

/// <summary>
/// Renders a 24x24 Fluent UI System Icon geometry preserving its native 24x24 optical artboard
/// (avoiding tight-box stretching and antialiased edge clipping common with PathIcon).
/// </summary>
public sealed class FluentIcon : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<FluentIcon, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        TextElement.ForegroundProperty.AddOwner<FluentIcon>();

    public static readonly StyledProperty<Geometry?> AccentDataProperty =
        AvaloniaProperty.Register<FluentIcon, Geometry?>(nameof(AccentData));

    public static readonly StyledProperty<IBrush?> AccentForegroundProperty =
        AvaloniaProperty.Register<FluentIcon, IBrush?>(nameof(AccentForeground));

    public Geometry? Data
    {
        get => GetValue(DataProperty);
        set => SetValue(DataProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Geometry? AccentData
    {
        get => GetValue(AccentDataProperty);
        set => SetValue(AccentDataProperty, value);
    }

    public IBrush? AccentForeground
    {
        get => GetValue(AccentForegroundProperty);
        set => SetValue(AccentForegroundProperty, value);
    }

    static FluentIcon()
    {
        ClipToBoundsProperty.OverrideDefaultValue<FluentIcon>(false);
        AffectsRender<FluentIcon>(DataProperty, ForegroundProperty, AccentDataProperty, AccentForegroundProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;

        var primary = Data is { } g && Foreground is { } b ? (g, b) : ((Geometry, IBrush)?)null;
        var accentBrush = AccentForeground ?? Foreground;
        var accent = AccentData is { } ag && accentBrush is { } ab ? (ag, ab) : ((Geometry, IBrush)?)null;
        if (primary is null && accent is null) return;

        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24.0;
        var offsetX = (Bounds.Width - 24.0 * scale) / 2.0;
        var offsetY = (Bounds.Height - 24.0 * scale) / 2.0;

        using (context.PushTransform(Matrix.CreateTranslation(offsetX, offsetY)))
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            if (primary is { } p)
                context.DrawGeometry(p.Item2, null, p.Item1);
            if (accent is { } a)
                context.DrawGeometry(a.Item2, null, a.Item1);
        }
    }
}
