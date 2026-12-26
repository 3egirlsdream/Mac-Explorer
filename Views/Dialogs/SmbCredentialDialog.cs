using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

internal sealed record SmbCredentialsInput(string Domain, string Username, string Password);

internal static class SmbCredentialDialog
{
    public static async Task<SmbCredentialsInput?> PromptAsync(
        Window? owner,
        string targetPath,
        SmbShareErrorKind errorKind)
    {
        if (owner == null)
            return null;

        var dialog = new DialogWindow
        {
            Title = LocalizationText.Get("network.smb_cred.title"),
            Width = 390,
            MinWidth = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.Styles.Add(new StyleInclude(new Uri("avares://MacExplorer/"))
        {
            Source = new Uri("avares://MacExplorer/Views/Dialogs/SettingsStyles.axaml")
        });
        dialog.TitleBarContent = new TextBlock
        {
            Text = LocalizationText.Get("network.smb_cred.title"),
            Classes = { "dialog-window-title", "centered" }
        };

        var userBox = new TextBox
        {
            Classes = { "settings-inline-input" },
            PlaceholderText = LocalizationText.Get("ui.518")
        };
        var passBox = new TextBox
        {
            Classes = { "settings-inline-input" },
            PasswordChar = '•',
            PlaceholderText = LocalizationText.Get("ui.510")
        };
        var domainBox = new TextBox
        {
            Classes = { "settings-inline-input" },
            PlaceholderText = LocalizationText.Get("network.optional")
        };

        static Border BuildRow(string label, Control editor, bool divider)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("76,*"),
                ColumnSpacing = 8
            };
            var text = new TextBlock
            {
                Text = label,
                Classes = { "settings-label" },
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(editor, 1);
            grid.Children.Add(text);
            grid.Children.Add(editor);
            var row = new Border
            {
                Padding = new Thickness(14, 4),
                MinHeight = 36,
                Child = grid
            };
            row.Classes.Add("settings-compact-row");
            if (divider) row.Classes.Add("settings-divider");
            return row;
        }

        var messageKey = errorKind == SmbShareErrorKind.CredentialConflict
            ? "network.windows-credential-conflict"
            : "network.smb_cred.message";
        var hint = new TextBlock
        {
            Text = LocalizationText.Get(messageKey, targetPath),
            Classes = { "settings-description" },
            TextWrapping = Avalonia.Media.TextWrapping.Wrap
        };

        var group = new Border
        {
            Classes = { "settings-group" },
            Child = new StackPanel
            {
                Children =
                {
                    BuildRow(LocalizationText.Get("ui.518"), userBox, divider: true),
                    BuildRow(LocalizationText.Get("ui.510"), passBox, divider: true),
                    BuildRow(LocalizationText.Get("network.domain"), domainBox, divider: false)
                }
            }
        };

        var cancel = new AppButton
        {
            Content = LocalizationText.Get("ui.094"),
            Classes = { "secondary", "compact" },
            IsCancel = true
        };
        cancel.Click += (_, _) => dialog.Close(null);

        var confirm = new AppButton
        {
            Content = LocalizationText.Get("ui.499"),
            Classes = { "primary", "compact" },
            IsDefault = true
        };
        confirm.Click += (_, _) => dialog.Close(new SmbCredentialsInput(
            domainBox.Text?.Trim() ?? string.Empty,
            userBox.Text?.Trim() ?? string.Empty,
            passBox.Text ?? string.Empty));

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, confirm }
        };

        dialog.Content = new Border
        {
            Padding = new Thickness(16, 12, 16, 14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children = { hint, group, buttons }
            }
        };
        dialog.Opened += (_, _) => userBox.Focus();

        return await dialog.ShowDialog<SmbCredentialsInput?>(owner);
    }
}
