using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Read-only compact macOS-style usage guide dialog showing how and where
/// to trigger each command, dynamic menu, sidebar item, and file decoration.
/// </summary>
public sealed class PluginUsageDialog : DialogWindow
{
    public PluginUsageDialog(PluginManifest manifest, bool groupedInExtensions)
    {
        var displayName = manifest.Id == PluginManager.BuiltInId
            ? LocalizationText.Get(manifest.Name)
            : manifest.Name;
        var summary = PluginUsageGuide.Build(manifest, groupedInExtensions);

        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = LocalizationText.Get("plugins.usage.dialog_title", displayName);
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = 480;
        MinWidth = 380;
        MaxHeight = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowTitleBarDivider = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        var body = new StackPanel { Spacing = 12, Margin = new Thickness(16, 12, 16, 16) };

        var headerRows = new StackPanel();
        headerRows.Children.Add(new Border
        {
            Classes = { "settings-row" },
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new TextBlock
                    {
                        Text = LocalizationText.Get("plugins.usage.entry_label"),
                        Classes = { "settings-description" },
                        FontSize = 11.5
                    },
                    new TextBlock
                    {
                        Text = summary.EntryHint,
                        Classes = { "settings-label" },
                        FontWeight = FontWeight.Medium,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }
        });
        body.Children.Add(new Border { Classes = { "settings-group" }, Child = headerRows });

        var section = new StackPanel { Spacing = 6 };
        section.Children.Add(new TextBlock
        {
            Text = LocalizationText.Get("plugins.usage.section_title"),
            Classes = { "settings-section-title" }
        });

        var list = new StackPanel();
        if (summary.Entries.Count == 0)
        {
            list.Children.Add(new Border
            {
                Classes = { "settings-row" },
                Child = new TextBlock
                {
                    Text = LocalizationText.Get("plugins.usage.fallback"),
                    Classes = { "settings-description" },
                    TextWrapping = TextWrapping.Wrap
                }
            });
        }
        else
        {
            for (var i = 0; i < summary.Entries.Count; i++)
            {
                var entry = summary.Entries[i];
                var stack = new StackPanel { Spacing = 3 };
                stack.Children.Add(new TextBlock
                {
                    Text = entry.Title,
                    Classes = { "settings-label" },
                    FontWeight = FontWeight.Medium,
                    TextWrapping = TextWrapping.Wrap
                });
                stack.Children.Add(new TextBlock
                {
                    Text = LocalizationText.Get("plugins.usage.trigger_line", entry.HowToTrigger),
                    Classes = { "settings-description" },
                    TextWrapping = TextWrapping.Wrap
                });
                stack.Children.Add(new TextBlock
                {
                    Text = LocalizationText.Get("plugins.usage.location_line", entry.WhereToFind),
                    Classes = { "settings-description" },
                    TextWrapping = TextWrapping.Wrap
                });
                if (!string.IsNullOrWhiteSpace(entry.FullFormats))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = LocalizationText.Get("plugins.usage.all_formats_line", entry.FullFormats),
                        Classes = { "settings-description" },
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                var row = new Border { Classes = { "settings-row" }, Child = stack };
                if (i < summary.Entries.Count - 1) row.Classes.Add("settings-divider");
                list.Children.Add(row);
            }
        }

        section.Children.Add(new Border { Classes = { "settings-group" }, Child = list });
        body.Children.Add(section);

        Content = new ScrollViewer
        {
            MaxHeight = 492,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };
    }
}
