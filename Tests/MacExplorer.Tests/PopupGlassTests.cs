using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiquidGlassAvaloniaUI;
using Xunit;
using MacExplorer.Controls;

namespace MacExplorer.Tests;

[Trait("Area", "PopupGlass")]
public sealed class PopupGlassTests
{
    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void CaptureKeepsInsertionOrderAndStableZIndexOrder()
    {
        var painted = new List<string>();
        var first = new OrderedCaptureProbe("first", painted);
        var second = new OrderedCaptureProbe("second", painted);
        var third = new OrderedCaptureProbe("third", painted);
        var root = new Grid { Children = { first, second, third } };
        root.Measure(new Size(100, 100)); root.Arrange(new Rect(0, 0, 100, 100));
        var render = typeof(LiquidGlassSurface).Assembly.GetType("LiquidGlassAvaloniaUI.LiquidGlassVisualRenderer")!
            .GetMethod("Render", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        using var drawing = new DrawingGroup().Open();
        render.Invoke(null, [drawing, root, new Rect(root.Bounds.Size), null, true]);
        Assert.Equal(new[] { "first", "second", "third" }, painted);
        painted.Clear(); first.ZIndex = 2;
        render.Invoke(null, [drawing, root, new Rect(root.Bounds.Size), null, true]);
        Assert.Equal(new[] { "second", "third", "first" }, painted);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void OffsetBackdropClipStaysInTargetCoordinates()
    {
        var probe = new OffsetCaptureProbe();
        probe.Measure(new Size(500, 400));
        probe.Arrange(new Rect(0, 0, 500, 400));
        var render = typeof(LiquidGlassSurface).Assembly.GetType("LiquidGlassAvaloniaUI.LiquidGlassVisualRenderer")!
            .GetMethod("Render", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var group = new DrawingGroup();
        using (var drawing = group.Open()) render.Invoke(null, [drawing, probe, new Rect(200, 100, 80, 60), null, true]);
        Assert.Equal(new Rect(0, 0, 80, 60), group.GetBounds());
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void SmallBackdropClipSkipsOffscreenContentInsideClippedPanels()
    {
        var outside = new CaptureProbe { Width = 40, Height = 40 };
        var inside = new CaptureProbe { Width = 40, Height = 40 };
        Canvas.SetLeft(inside, 185);
        Canvas.SetTop(inside, 85);
        var translated = new Canvas { Width = 300, Height = 200, ClipToBounds = true, Children = { outside, inside } };
        Canvas.SetLeft(translated, 100);
        Canvas.SetTop(translated, 50);
        var root = new Canvas { ClipToBounds = true, Children = { translated } };
        root.Measure(new Size(500, 400));
        root.Arrange(new Rect(0, 0, 500, 400));

        var render = typeof(LiquidGlassSurface).Assembly.GetType("LiquidGlassAvaloniaUI.LiquidGlassVisualRenderer")!
            .GetMethod("Render", BindingFlags.Public | BindingFlags.Static)!;
        using var drawing = new DrawingGroup().Open();
        render.Invoke(null, [drawing, root, new Rect(290, 140, 20, 20), null, true]);

        Assert.Equal(0, outside.RenderCount);
        Assert.Equal(1, inside.RenderCount);
    }

    private sealed class OffsetCaptureProbe : Control
    {
        public override void Render(DrawingContext context) => context.DrawRectangle(Brushes.CornflowerBlue, null, new Rect(200, 100, 80, 60));
    }

    private sealed class OrderedCaptureProbe(string name, List<string> painted) : Control
    {
        public override void Render(DrawingContext context) => painted.Add(name);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void UnchangedBackdropReusesSnapshotButPixelChangeOutsideSampleGridDoesNot()
    {
        var info = new SkiaSharp.SKImageInfo(64, 64, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        var bytes = new byte[info.BytesSize];
        using var image = SkiaSharp.SKImage.FromPixelCopy(info, bytes);
        var matches = typeof(LiquidGlassSurface).Assembly
            .GetType("LiquidGlassAvaloniaUI.LiquidGlassBackdropProvider")!
            .GetMethod("MatchesSnapshotPixels", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool Reuses() => (bool)matches.Invoke(null, new object[] { bytes, bytes.Length, info.RowBytes, image })!;
        Assert.True(Reuses());
        // (1,1) is outside the old fingerprint's 8x8 sample positions.
        bytes[info.RowBytes + 4] = 1;
        Assert.False(Reuses());
        bytes[info.RowBytes + 4] = 0;
        Assert.True(Reuses());
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void GlassUnderHiddenPageDoesNotExpandBackdropCaptureAndReappearsNormally()
    {
        var glass = new LiquidGlassSurface();
        var page = new Grid { Children = { glass } };
        var window = new Window { Width = 600, Height = 400, Content = page };
        var boundsMethod = typeof(LiquidGlassSurface).Assembly
            .GetType("LiquidGlassAvaloniaUI.LiquidGlassBackdropProvider")!
            .GetMethod("TryCalculateControlVisualBounds", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool Participates() => (bool)boundsMethod.Invoke(null, new object?[] { glass, window, null })!;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.True(Participates());

            var renderer = typeof(TopLevel).GetProperty("Renderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var invalidate = renderer.GetType().GetMethod("TriggerSceneInvalidatedForUnitTests")!;
            var previous = LiquidGlassDiagnostics.Snapshot.DirtyRectAvailable;
            invalidate.Invoke(renderer, [new Rect(window.ClientSize)]);
            Assert.Equal(previous + 1, LiquidGlassDiagnostics.Snapshot.DirtyRectAvailable);

            page.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(glass.IsVisible);
            Assert.True(glass.Bounds.Width > 0);
            Assert.False(Participates());
            page.IsVisible = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(Participates());
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void PopupCaptureIncludesPageContentWithoutCapturingMenusOrChangingSidebarCapture()
    {
        var page = new CaptureProbe();
        var menu = new CaptureProbe();
        LiquidGlassBackdrop.SetIsExcludedFromCapture(page, true);
        LiquidGlassBackdrop.SetIsExcludedFromForegroundCapture(menu, true);
        LiquidGlassBackdrop.SetIsExcludedFromCapture(menu, true);
        var root = new Grid { Children = { page, menu } };
        root.Measure(new Size(200, 200));
        root.Arrange(new Rect(0, 0, 200, 200));
        var renderer = typeof(LiquidGlassSurface).Assembly.GetType("LiquidGlassAvaloniaUI.LiquidGlassVisualRenderer")!
            .GetMethod("Render", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        using var context = new DrawingGroup().Open();
        renderer.Invoke(null, new object?[] { context, root, new Rect(root.Bounds.Size), null, false });
        Assert.Equal(0, page.RenderCount);
        renderer.Invoke(null, new object?[] { context, root, new Rect(root.Bounds.Size), null, true });
        Assert.Equal(1, page.RenderCount);
        Assert.Equal(0, menu.RenderCount);
        renderer.Invoke(null, new object?[] { context, root, new Rect(root.Bounds.Size), null, false });
        Assert.Equal(1, page.RenderCount);
    }

    private sealed class CaptureProbe : Control
    {
        public int RenderCount { get; private set; }
        public override void Render(DrawingContext context) => RenderCount++;
    }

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
                var glass = Assert.Single(menu.GetVisualDescendants().OfType<LiquidGlassSurface>());
                Assert.True(glass.Bounds.Width > 0);
                Assert.True(glass.CaptureForeground);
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
                var childGlass = Assert.Single(popup.Child!.GetVisualDescendants().OfType<LiquidGlassSurface>());
                AssertShadowFitsClippingAncestors(childGlass);
                Assert.Equal(glass.SurfaceColor, childGlass.SurfaceColor);
                Assert.True(leaf.IsAttachedToVisualTree());
                window.RequestedThemeVariant = dark ? ThemeVariant.Light : ThemeVariant.Dark;
                Dispatcher.UIThread.RunJobs();
                AssertSameCard(rootSurface, childSurface);
                Assert.Equal(glass.SurfaceColor, childGlass.SurfaceColor);
                Assert.Equal(dark ? 6 : 0, childGlass.RefractionAmount);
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
        var combo = new AppComboBox { Width = 220, ItemsSource = new[] { "First", "Second", "Third" }, SelectedIndex = 0 };
        var window = InputAppearanceTests.CreateWindow(combo, dark);
        try
        {
            combo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            var popup = combo.GetVisualDescendants().OfType<Popup>().Single();
            var glass = Assert.Single(popup.Child!.GetVisualDescendants().OfType<LiquidGlassSurface>());
            AssertShadowFitsClippingAncestors(glass);
        }
        finally { combo.IsDropDownOpen = false; window.Close(); }
    }

    private static void AssertShadowFitsClippingAncestors(LiquidGlassSurface glass)
    {
        var pad = Math.Ceiling(glass.ShadowRadius * 3) + 1;
        var offset = glass.ShadowOffset;
        var shadow = new Rect(glass.Bounds.Size).Inflate(new Thickness(
            pad + Math.Max(0, -offset.X), pad + Math.Max(0, -offset.Y),
            pad + Math.Max(0, offset.X), pad + Math.Max(0, offset.Y)));
        var root = TopLevel.GetTopLevel(glass)!;
        foreach (var ancestor in glass.GetVisualAncestors().Where(x => x.ClipToBounds || ReferenceEquals(x, root)))
        {
            var transform = glass.TransformToVisual(ancestor)!.Value;
            Assert.True(new Rect(ancestor.Bounds.Size).Contains(shadow.TransformToAABB(transform)),
                $"{ancestor.GetType().Name} clips the popup shadow");
        }
    }

}
