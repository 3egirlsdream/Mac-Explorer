using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace MacExplorer.Controls;

/// <summary>Keeps preview libraries from substituting their own scrollbar templates.</summary>
public sealed class AppScrollBarTheme : ControlTheme
{
    private static FluentTheme? _fallbackSource;

    public AppScrollBarTheme()
    {
        TargetType = typeof(ScrollBar);
        // Reuse the app's already-loaded FluentTheme instead of instantiating a second full dictionary on startup.
        FluentTheme? source = null;
        if (Application.Current?.Styles is { } styles)
        {
            foreach (var style in styles)
            {
                if (style is FluentTheme existing)
                {
                    source = existing;
                    break;
                }
            }
        }
        source ??= (_fallbackSource ??= new FluentTheme());
        source.TryGetResource(typeof(ScrollBar), ThemeVariant.Default, out var theme);
        BasedOn = (ControlTheme)theme!;
    }
}
