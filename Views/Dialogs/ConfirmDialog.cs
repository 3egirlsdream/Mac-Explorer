using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MacExplorer.Controls;

namespace MacExplorer.Views.Dialogs;

internal sealed class ConfirmDialog : DialogWindow
{
    internal ConfirmDialog(string title, string message, string accept, string cancelText = "取消", bool isDanger = false)
    {
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Styles.Add(new DialogSettingsStyles());
        title = MacExplorer.Services.Impl.LocalizationText.Get(title);
        message = MacExplorer.Services.Impl.LocalizationText.Get(message);
        accept = MacExplorer.Services.Impl.LocalizationText.Get(accept);
        cancelText = MacExplorer.Services.Impl.LocalizationText.Get(cancelText);
        Title = title;
        TitleBarContent = new TextBlock { Text = title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, title);
        Width = 440; MinWidth = 340; SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var cancel = new AppButton { Content = cancelText, Classes = { "secondary", "compact" }, IsCancel = true };
        var confirm = new AppButton { Content = accept, Classes = { isDanger ? "danger" : "primary", "compact" }, IsDefault = true };
        cancel.Click += (_, _) => Close(false);
        confirm.Click += (_, _) => Close(true);
        Content = new StackPanel { Margin = new Thickness(16), Spacing = 12, Children =
        {
            new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, Classes = { "settings-description" } },
            new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                Spacing = 8, Children = { cancel, confirm } }
        } };
        Opened += (_, _) => confirm.Focus();
    }
}
