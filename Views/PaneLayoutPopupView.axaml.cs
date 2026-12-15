using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace MacExplorer.Views;

public partial class PaneLayoutPopupView : UserControl
{
    internal event EventHandler<RoutedEventArgs>? LayoutChosen;

    public PaneLayoutPopupView()
    {
        InitializeComponent();
    }

    internal Popup PopupControl => PaneLayoutPopup;

    private void OnLayoutChoiceClick(object? sender, RoutedEventArgs e)
        => LayoutChosen?.Invoke(sender, e);
}
