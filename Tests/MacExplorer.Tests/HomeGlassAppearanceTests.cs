using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using MacExplorer.Controls;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Smoke", "UI")]
[Trait("Area", "Home")]
public sealed class HomeGlassAppearanceTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CardAndExpansionShareMaterialAndDarkMaterialMatchesSidebar(bool dark)
    {
        var card = new BackdropGlassSurface { Classes = { "home-glass" } };
        var expanded = new BackdropGlassSurface { Classes = { "home-glass", "home-expanded-glass" } };
        var window = new Window
        {
            Width = 400, Height = 300,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
            Content = new StackPanel { Children = { card, expanded } }
        };
        window.Styles.Add((Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/HomeStyles.axaml")));
        window.Show();
        try
        {
            AssertMaterial(card, expanded);
            Assert.Equal(card.CornerRadius, expanded.CornerRadius);
            Assert.IsType<BlurEffect>(card.BackdropLayer?.BackdropEffect);
            Assert.IsType<BlurEffect>(expanded.BackdropLayer?.BackdropEffect);
            if (dark)
            {
                var sidebar = new BackdropGlassSurface();
                SidebarAppearance.Apply(sidebar, true);
                AssertMaterial(sidebar, card);
                Assert.Equal(new Avalonia.CornerRadius(10), card.CornerRadius);
            }
        }
        finally { window.Close(); }
    }

    private static void AssertMaterial(BackdropGlassSurface expected, BackdropGlassSurface actual)
    {
        Assert.Equal(expected.SurfaceColor, actual.SurfaceColor);
        Assert.Equal(expected.BlurRadius, actual.BlurRadius);
        Assert.Equal(expected.BorderThickness, actual.BorderThickness);
    }
}
