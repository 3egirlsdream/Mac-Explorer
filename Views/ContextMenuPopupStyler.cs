using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Media;
using MacExplorer.Controls;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace MacExplorer.Views;

internal static class ContextMenuPopupStyler
{
    private const string SubmenuSurfaceClass = "context-submenu-surface";
    private const string SubmenuChevronPath = "M1.074 0.19L4.824 4.065A0.625 0.625 0 0 1 4.824 4.935L1.074 8.81A0.625 0.625 0 0 1 0.176 7.94L3.505 4.5L0.176 1.06A0.625 0.625 0 0 1 1.074 0.19Z";
    private static Geometry? _submenuChevronGeometry;

    public static void Attach(MenuItem item)
    {
        item.AttachedToVisualTree += (_, _) => Apply(item);
        item.SubmenuOpened += (_, _) =>
            Dispatcher.UIThread.Post(() => Apply(item), DispatcherPriority.Loaded);
    }

    private static void Apply(MenuItem item)
    {
        item.ApplyTemplate();
        if (item.GetTemplateDescendants().OfType<TextBlock>()
            .FirstOrDefault(t => t.Name == "PART_InputGestureText") is { } gesture
            && gesture.GetVisualParent() is Grid grid && !grid.Children.OfType<ShortcutText>().Any())
        {
            // Keep Fluent's converter and state brushes as the binding source.
            var label = new ShortcutText { Margin = gesture.Margin,
                HorizontalAlignment = gesture.HorizontalAlignment, VerticalAlignment = gesture.VerticalAlignment };
            label.Bind(TextBlock.TextProperty, gesture.GetObservable(TextBlock.TextProperty));
            label.Bind(TextBlock.FontFamilyProperty, gesture.GetObservable(TextBlock.FontFamilyProperty));
            label.Bind(TextBlock.FontSizeProperty, gesture.GetObservable(TextBlock.FontSizeProperty));
            label.Bind(TextBlock.ForegroundProperty, gesture.GetObservable(TextBlock.ForegroundProperty));
            Grid.SetColumn(label, Grid.GetColumn(gesture));
            Grid.SetRow(label, Grid.GetRow(gesture));
            gesture.IsVisible = false;
            grid.Children.Add(label);
        }
        if (item.GetTemplateDescendants().OfType<ShapePath>()
            .FirstOrDefault(p => p.Name == "PART_ChevronPath") is { } chevron)
        {
            // FluentTheme sets local Width/Height/Data on PART_ChevronPath, so override them on the instance.
            chevron.Width = 5;
            chevron.Height = 9;
            chevron.Stretch = Stretch.Uniform;
            chevron.Data = _submenuChevronGeometry ??= Geometry.Parse(SubmenuChevronPath);
        }
        foreach (var popup in item.GetVisualDescendants().OfType<Popup>())
        {
            popup.WindowManagerAddShadowHint = false;
            ApplySurfaceClass(popup);
        }

        foreach (var popup in item.GetTemplateDescendants().OfType<Popup>())
        {
            popup.WindowManagerAddShadowHint = false;
            ApplySurfaceClass(popup);
        }
    }

    private static void ApplySurfaceClass(Popup popup)
    {
        switch (popup.Child)
        {
            case Border border:
                border.Classes.Add(SubmenuSurfaceClass);
                break;
            case Control child:
                var surface = new Border { Child = child };
                surface.Classes.Add(SubmenuSurfaceClass);
                popup.Child = surface;
                break;
        }
    }
}
