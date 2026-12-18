using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Read-only result summary dialog for pure-action or batch Wasm plugins.
/// Follows the repo convention: no redundant bottom "Close" button (title bar close & Escape suffice).
/// </summary>
public sealed class PluginResultDialog : DialogWindow
{
    public PluginResultDialog(PluginResultViewSchema schema)
    {
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = string.IsNullOrWhiteSpace(schema.Title) ? LocalizationText.Get("处理结果") : schema.Title;
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = 480;
        MinWidth = 380;
        MaxHeight = 640;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        var body = new StackPanel { Spacing = 10, Margin = new Thickness(8, 6, 8, 6) };

        if (!string.IsNullOrWhiteSpace(schema.Summary))
        {
            body.Children.Add(new TextBlock
            {
                Text = schema.Summary,
                Classes = { "settings-label" },
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 0, 2, 2)
            });
        }

        if (schema.Items is { Length: > 0 })
        {
            var rows = new StackPanel();
            for (int i = 0; i < schema.Items.Length; i++)
            {
                var item = schema.Items[i];
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
                var label = new TextBlock
                {
                    Text = item.Label,
                    Classes = { "settings-description" },
                    VerticalAlignment = VerticalAlignment.Center
                };
                var value = new SelectableTextBlock
                {
                    Text = item.Value,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(label, 0);
                Grid.SetColumn(value, 1);
                row.Children.Add(label);
                row.Children.Add(value);

                if (item.Copyable && !string.IsNullOrEmpty(item.Value))
                {
                    var copyBtn = new AppButton
                    {
                        Content = LocalizationText.Get("复制"),
                        Classes = { "ghost", "compact" },
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var valToCopy = item.Value;
                    copyBtn.Click += async (_, _) =>
                    {
                        if (Clipboard != null) await Clipboard.SetTextAsync(valToCopy);
                    };
                    Grid.SetColumn(copyBtn, 2);
                    row.Children.Add(copyBtn);
                }

                var border = new Border { Classes = { "settings-row" }, Child = row };
                if (i < schema.Items.Length - 1) border.Classes.Add("settings-divider-row");
                rows.Children.Add(border);
            }

            body.Children.Add(new Border
            {
                Classes = { "settings-group" },
                Child = rows
            });
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 12, 0, 0)
        };

        if (!string.IsNullOrWhiteSpace(schema.CopyAllText))
        {
            var copyAll = new AppButton
            {
                Content = LocalizationText.Get("复制全部"),
                Classes = { "secondary", "compact" }
            };
            copyAll.Click += async (_, _) =>
            {
                if (Clipboard != null) await Clipboard.SetTextAsync(schema.CopyAllText);
            };
            actions.Children.Add(copyAll);
        }

        if (!string.IsNullOrWhiteSpace(schema.OpenUrl) &&
            Uri.TryCreate(schema.OpenUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https")
        {
            var openBtn = new AppButton
            {
                Content = string.IsNullOrWhiteSpace(schema.OpenUrlLabel) ? LocalizationText.Get("在浏览器中打开") : schema.OpenUrlLabel,
                Classes = { "primary", "compact" }
            };
            openBtn.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true }); } catch { }
            };
            actions.Children.Add(openBtn);
        }

        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(16, 12, 16, 16) };
        var scroller = new ScrollViewer
        {
            Margin = new Thickness(-8, -6, -8, -6),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            MaxHeight = 512,
            Content = body
        };
        Grid.SetRow(scroller, 0);
        root.Children.Add(scroller);
        if (actions.Children.Count > 0)
        {
            Grid.SetRow(actions, 1);
            root.Children.Add(actions);
        }
        Content = root;
    }
}
