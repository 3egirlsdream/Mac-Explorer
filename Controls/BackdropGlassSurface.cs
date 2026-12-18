using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace MacExplorer.Controls;

/// <summary>
/// Unified glass surface backed by Avalonia 12.2's GPU-accelerated <see cref="Visual.BackdropEffect"/>.
/// Separates the rounded, clipped backdrop blur layer from the unclipped exterior shadow layer.
/// </summary>
public class BackdropGlassSurface : ContentControl
{
    public static readonly StyledProperty<Color> SurfaceColorProperty =
        AvaloniaProperty.Register<BackdropGlassSurface, Color>(nameof(SurfaceColor), Colors.Transparent);

    public static readonly StyledProperty<double> BlurRadiusProperty =
        AvaloniaProperty.Register<BackdropGlassSurface, double>(nameof(BlurRadius), 0d);

    public static readonly StyledProperty<BackdropEffectCache?> BackdropCacheProperty =
        AvaloniaProperty.Register<BackdropGlassSurface, BackdropEffectCache?>(nameof(BackdropCache), null);

    public static readonly StyledProperty<BoxShadows> BoxShadowProperty =
        AvaloniaProperty.Register<BackdropGlassSurface, BoxShadows>(nameof(BoxShadow), default);

    public static readonly AttachedProperty<bool> IsCardEnabledProperty =
        AvaloniaProperty.RegisterAttached<BackdropGlassSurface, Border, bool>("IsCardEnabled");

    public static bool GetIsCardEnabled(Border border) => border.GetValue(IsCardEnabledProperty);
    public static void SetIsCardEnabled(Border border, bool value) => border.SetValue(IsCardEnabledProperty, value);

    private Border? _backdropLayer;
    private Border? _shadowLayer;
    private SolidColorBrush? _surfaceBrush;

    static BackdropGlassSurface()
    {
        ClipToBoundsProperty.OverrideDefaultValue<BackdropGlassSurface>(false);
        BackgroundProperty.OverrideDefaultValue<BackdropGlassSurface>(Brushes.Transparent);
        BorderBrushProperty.OverrideDefaultValue<BackdropGlassSurface>(Brushes.Transparent);
        BorderThicknessProperty.OverrideDefaultValue<BackdropGlassSurface>(default);
        TemplateProperty.OverrideDefaultValue<BackdropGlassSurface>(
            new FuncControlTemplate<BackdropGlassSurface>(BuildTemplate));

        SurfaceColorProperty.Changed.AddClassHandler<BackdropGlassSurface>((s, _) => s.SyncSurfaceBrush());
        BlurRadiusProperty.Changed.AddClassHandler<BackdropGlassSurface>((s, _) => s.SyncBackdropEffect());
        BackdropCacheProperty.Changed.AddClassHandler<BackdropGlassSurface>((s, _) => s.SyncBackdropCache());
        BoxShadowProperty.Changed.AddClassHandler<BackdropGlassSurface>((s, _) => s.SyncBoxShadow());

        IsCardEnabledProperty.Changed.AddClassHandler<Border>((border, change) =>
        {
            if (change.GetNewValue<bool>())
            {
                border.AttachedToVisualTree += OnCardAttached;
                if (border.Child != null || border.Parent != null)
                    InstallCardGlass(border);
            }
            else
            {
                border.AttachedToVisualTree -= OnCardAttached;
                UninstallCardGlass(border);
            }
        });
    }

    private static void OnCardAttached(object? sender, VisualTreeAttachmentEventArgs e)
        => InstallCardGlass((Border)sender!);

    private static void InstallCardGlass(Border border)
    {
        if (border.Child is CardGlassPanel) return;
        var content = border.Child;
        border.Child = null;
        border.Child = new CardGlassPanel(border, content);
    }

    private static void UninstallCardGlass(Border border)
    {
        if (border.Child is not CardGlassPanel panel) return;
        panel.Detach();
        var content = panel.ContentHost.Child;
        panel.ContentHost.Child = null;
        border.Child = content;
    }

    private sealed class CardGlassPanel : Grid
    {
        private readonly Border _owner;
        public Border ContentHost { get; }

        public CardGlassPanel(Border owner, Control? content)
        {
            _owner = owner;
            ClipToBounds = false;
            var glass = new BackdropGlassSurface { Classes = { "card-glass" }, IsHitTestVisible = false };
            glass.Bind(CornerRadiusProperty, owner.GetObservable(Border.CornerRadiusProperty));
            ContentHost = new Border { Child = content };
            Children.Add(glass);
            Children.Add(ContentHost);
            _owner.PropertyChanged += OnOwnerChanged;
            UpdatePadding();
        }

        public void Detach() => _owner.PropertyChanged -= OnOwnerChanged;

        private void UpdatePadding()
        {
            var p = _owner.Padding;
            Margin = new Thickness(-p.Left, -p.Top, -p.Right, -p.Bottom);
            ContentHost.Padding = p;
        }

        private void OnOwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Decorator.PaddingProperty) UpdatePadding();
        }
    }

    public Color SurfaceColor
    {
        get => GetValue(SurfaceColorProperty);
        set => SetValue(SurfaceColorProperty, value);
    }

    public double BlurRadius
    {
        get => GetValue(BlurRadiusProperty);
        set => SetValue(BlurRadiusProperty, value);
    }

    public BackdropEffectCache? BackdropCache
    {
        get => GetValue(BackdropCacheProperty);
        set => SetValue(BackdropCacheProperty, value);
    }

    public BoxShadows BoxShadow
    {
        get => GetValue(BoxShadowProperty);
        set => SetValue(BoxShadowProperty, value);
    }

    internal Border? BackdropLayer => _backdropLayer;

    private static Control BuildTemplate(BackdropGlassSurface owner, INameScope scope)
    {
        var backdrop = new Border
        {
            Name = "PART_Backdrop",
            ClipToBounds = true,
            IsHitTestVisible = false,
            BackdropEffectBoundsSource = BackdropEffectBoundsSource.Layout
        };
        backdrop.Bind(Border.CornerRadiusProperty, owner.GetObservable(CornerRadiusProperty));
        backdrop.Bind(Border.BorderBrushProperty, owner.GetObservable(BorderBrushProperty));
        backdrop.Bind(Border.BorderThicknessProperty, owner.GetObservable(BorderThicknessProperty));
        scope.Register(backdrop.Name, backdrop);

        var shadow = new Border
        {
            Name = "PART_Shadow",
            ClipToBounds = false,
            IsHitTestVisible = false,
            Background = Brushes.Transparent
        };
        shadow.Bind(Border.CornerRadiusProperty, owner.GetObservable(CornerRadiusProperty));
        scope.Register(shadow.Name, shadow);

        var presenter = new ContentPresenter
        {
            Name = "PART_ContentPresenter"
        };
        presenter.Bind(ContentPresenter.ContentProperty, owner.GetObservable(ContentProperty));
        presenter.Bind(ContentPresenter.ContentTemplateProperty, owner.GetObservable(ContentTemplateProperty));
        presenter.Bind(ContentPresenter.PaddingProperty, owner.GetObservable(PaddingProperty));
        presenter.Bind(ContentPresenter.HorizontalContentAlignmentProperty, owner.GetObservable(HorizontalContentAlignmentProperty));
        presenter.Bind(ContentPresenter.VerticalContentAlignmentProperty, owner.GetObservable(VerticalContentAlignmentProperty));
        scope.Register(presenter.Name, presenter);

        var root = new Grid { ClipToBounds = false };
        root.Children.Add(backdrop);
        root.Children.Add(shadow);
        root.Children.Add(presenter);
        return root;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _backdropLayer = e.NameScope.Find<Border>("PART_Backdrop");
        _shadowLayer = e.NameScope.Find<Border>("PART_Shadow");
        SyncSurfaceBrush();
        SyncBackdropEffect();
        SyncBackdropCache();
        SyncBoxShadow();
    }

    private void SyncSurfaceBrush()
    {
        if (_backdropLayer is null)
            return;

        var color = SurfaceColor;
        if (color.A == 0)
        {
            _backdropLayer.Background = Brushes.Transparent;
            return;
        }

        _surfaceBrush ??= new SolidColorBrush();
        _surfaceBrush.Color = color;
        _backdropLayer.Background = _surfaceBrush;
    }

    private void SyncBackdropEffect()
    {
        if (_backdropLayer is null)
            return;

        var radius = BlurRadius;
        if (radius > 0.01 && double.IsFinite(radius))
        {
            if (_backdropLayer.BackdropEffect is BlurEffect existing)
                existing.Radius = radius;
            else
                _backdropLayer.BackdropEffect = new BlurEffect { Radius = radius };
        }
        else
        {
            _backdropLayer.BackdropEffect = null;
        }
    }

    private void SyncBackdropCache()
    {
        if (_backdropLayer is null)
            return;

        _backdropLayer.BackdropEffectCache = BackdropCache;
    }

    private void SyncBoxShadow()
    {
        if (_shadowLayer is null)
            return;

        var shadow = BoxShadow;
        var hasVisibleShadow = false;
        foreach (var item in shadow)
        {
            if (item.Color.A > 0 && (item.Blur > 0 || item.Spread > 0 || item.OffsetX != 0 || item.OffsetY != 0))
            {
                hasVisibleShadow = true;
                break;
            }
        }
        _shadowLayer.BoxShadow = hasVisibleShadow ? shadow : default;
        _shadowLayer.IsVisible = hasVisibleShadow;
    }
}
