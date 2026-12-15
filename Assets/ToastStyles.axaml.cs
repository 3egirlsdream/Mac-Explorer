using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace MacExplorer.Assets;

public sealed class ToastStyles : Styles
{
    public ToastStyles() => AvaloniaXamlLoader.Load(this);
}
