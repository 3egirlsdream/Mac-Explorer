using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace MacExplorer.Assets;

internal sealed partial class VerticalTabBarButtonStyles : Styles
{
    public VerticalTabBarButtonStyles() => AvaloniaXamlLoader.Load(this);
}

internal sealed partial class MarkdownEditorButtonStyles : Styles
{
    public MarkdownEditorButtonStyles() => AvaloniaXamlLoader.Load(this);
}

internal sealed partial class CopilotButtonStyles : Styles
{
    public CopilotButtonStyles() => AvaloniaXamlLoader.Load(this);
}

internal sealed partial class SettingsButtonStyles : Styles
{
    public SettingsButtonStyles() => AvaloniaXamlLoader.Load(this);
}
