using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "PopupGlass")]
public sealed class PopupGlassTests
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "UI")]
    public void NestedMenusKeepGlassAfterReopeningAndThemeChanges(bool dark)
    {
        var target = new Button { Content = "Open" };
        var leaf = new MenuItem { Header = "Leaf" };
        var parent = new MenuItem { Header = "Parent", Items = { leaf } };
        var menu = new ContextMenu { Items = { parent } };
        target.ContextMenu = menu;
        var window = InputAppearanceTests.CreateWindow(target, dark);
        try
        {
            for (var i = 0; i < 2; i++)
            {
                menu.Open(target);
                Dispatcher.UIThread.RunJobs();
                var glass = Assert.Single(menu.GetVisualDescendants().OfType<BackdropGlassSurface>());
                Assert.True(glass.Bounds.Width > 0);
                Assert.Equal(dark ? 24 : 18, glass.BlurRadius);
                var blur = Assert.IsType<BlurEffect>(glass.BackdropLayer?.BackdropEffect);
                Assert.Equal(dark ? 24 : 18, blur.Radius);
                AssertShadowFitsClippingAncestors(glass);
                parent.IsSelected = true;
                var hover = parent.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "PART_LayoutRoot");
                Assert.Equal(parent.FindResource(parent.ActualThemeVariant, "SidebarHoverBrush"), hover.Background);
                Assert.Equal(parent.FindResource(parent.ActualThemeVariant, "SidebarHoverOutline"), hover.BoxShadow);
                parent.IsSubMenuOpen = true;
                Dispatcher.UIThread.RunJobs();
                var popup = parent.GetVisualDescendants().OfType<Popup>().Single();
                var rootSurface = menu.GetVisualDescendants().OfType<Border>()
                    .Single(x => x.Classes.Contains("context-submenu-surface"));
                var childSurface = Assert.IsType<Border>(popup.Child);
                AssertSameCard(rootSurface, childSurface);
                var childGlass = Assert.Single(popup.Child!.GetVisualDescendants().OfType<BackdropGlassSurface>());
                AssertShadowFitsClippingAncestors(childGlass);
                Assert.Equal(glass.SurfaceColor, childGlass.SurfaceColor);
                Assert.IsType<BlurEffect>(childGlass.BackdropLayer?.BackdropEffect);
                Assert.True(leaf.IsAttachedToVisualTree());
                window.RequestedThemeVariant = dark ? ThemeVariant.Light : ThemeVariant.Dark;
                Dispatcher.UIThread.RunJobs();
                AssertSameCard(rootSurface, childSurface);
                Assert.Equal(glass.SurfaceColor, childGlass.SurfaceColor);
                menu.Close();
                window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            }
        }
        finally { menu.Close(); window.Close(); }
    }

    private static void AssertSameCard(Border expected, Border actual)
    {
        Assert.Equal(expected.Background, actual.Background);
        Assert.Equal(expected.BorderBrush, actual.BorderBrush);
        Assert.Equal(expected.BorderThickness, actual.BorderThickness);
        Assert.Equal(expected.CornerRadius, actual.CornerRadius);
        Assert.Equal(expected.Padding, actual.Padding);
        Assert.Equal(expected.Margin, actual.Margin);
        Assert.Equal(expected.BoxShadow, actual.BoxShadow);
        Assert.Equal(expected.ClipToBounds, actual.ClipToBounds);
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "UI")]
    public void DropdownShadowFitsItsPopupWindow(bool dark)
    {
        var combo = new AppComboBox { Width = 220, Margin = new Thickness(16), ItemsSource = new[] { "First", "Second", "Third" }, SelectedIndex = 0 };
        var window = InputAppearanceTests.CreateWindow(combo, dark);
        try
        {
            combo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            var popup = combo.GetVisualDescendants().OfType<Popup>().Single();
            var glass = Assert.Single(popup.Child!.GetVisualDescendants().OfType<BackdropGlassSurface>());
            Assert.IsType<BlurEffect>(glass.BackdropLayer?.BackdropEffect);
            AssertShadowFitsClippingAncestors(glass);
        }
        finally { combo.IsDropDownOpen = false; window.Close(); }
    }

    private static void AssertShadowFitsClippingAncestors(BackdropGlassSurface glass)
    {
        double left = 0, top = 0, right = 0, bottom = 0;
        foreach (var item in glass.BoxShadow)
        {
            if (item.Color.A == 0) continue;
            var pad = Math.Ceiling(item.Blur + item.Spread);
            left = Math.Max(left, pad + Math.Max(0, -item.OffsetX));
            top = Math.Max(top, pad + Math.Max(0, -item.OffsetY));
            right = Math.Max(right, pad + Math.Max(0, item.OffsetX));
            bottom = Math.Max(bottom, pad + Math.Max(0, item.OffsetY));
        }
        var shadow = new Rect(glass.Bounds.Size).Inflate(new Thickness(left, top, right, bottom));
        var root = TopLevel.GetTopLevel(glass)!;
        foreach (var ancestor in glass.GetVisualAncestors().Where(x => x.ClipToBounds || ReferenceEquals(x, root)))
        {
            var transform = glass.TransformToVisual(ancestor)!.Value;
            var aabb = shadow.TransformToAABB(transform);
            var parentBorder = glass.GetVisualAncestors().OfType<Border>().FirstOrDefault(b => PopupGlass.GetIsEnabled(b));
            Assert.True(new Rect(ancestor.Bounds.Size).Contains(aabb),
                $"{ancestor.GetType().Name} (bounds={ancestor.Bounds}) clips the popup shadow {aabb} (glass={glass.Bounds}, parentMargin={parentBorder?.Margin}, parentBounds={parentBorder?.Bounds})");
        }
    }
}
