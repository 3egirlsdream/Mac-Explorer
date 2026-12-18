using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Standalone DialogWindow wrapper for A2UI Plugin Surfaces (`presentation: "dialog"`).
/// Places title, subtitle and header action buttons into the transparent macOS TitleBar.
/// </summary>
public sealed class PluginSurfaceDialog : DialogWindow
{
    private readonly PluginSurfaceView _surfaceView;
    private readonly TextBlock _titleText = new() { Classes = { "dialog-window-title" } };
    private readonly TextBlock _subtitleText = new() { Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };

    public PluginSurfaceDialog(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceSchema initial,
        bool ownsSession,
        CancellationToken token,
        string[]? transientAuthorizedRoots = null)
    {
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = string.IsNullOrWhiteSpace(initial.Title) ? session.Manifest.Name : initial.Title;
        Width = Math.Clamp(initial.Width > 0 ? initial.Width : 960, 480, 1400);
        Height = Math.Clamp(initial.Height > 0 ? initial.Height : 660, 380, 920);
        MinWidth = 480;
        MinHeight = 360;
        CanResize = initial.Resizable;
        bool edgeToEdge = initial.Root?.Type is "pane" or "split_pane";
        ShowTitleBarDivider = edgeToEdge;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        _surfaceView = new PluginSurfaceView(session, invocation, initial, ownsSession, showEmbeddedHeader: false, token, transientAuthorizedRoots);
        _surfaceView.Completed += result => Close(result);
        _surfaceView.HeaderChanged += (title, subtitle) =>
        {
            Title = title;
            _titleText.Text = title;
            if (subtitle != null)
            {
                _subtitleText.Text = string.IsNullOrWhiteSpace(subtitle) ? "" : "·  " + subtitle;
                _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(subtitle);
            }
        };

        _titleText.Text = Title;
        _subtitleText.Text = string.IsNullOrWhiteSpace(initial.Subtitle) ? "" : "·  " + initial.Subtitle;
        _subtitleText.IsVisible = !string.IsNullOrWhiteSpace(initial.Subtitle);

        var titleBarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = OperatingSystem.IsWindows() ? new Thickness(8, 0, 8, 0) : new Thickness(0, 0, 8, 0)
        };
        var titleStack = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Grid.SetColumn(_titleText, 0);
        Grid.SetColumn(_subtitleText, 1);
        titleStack.Children.Add(_titleText);
        titleStack.Children.Add(_subtitleText);
        WindowDecorationProperties.SetElementRole(_surfaceView.HeaderActionsHost, WindowDecorationsElementRole.User);
        Grid.SetColumn(titleStack, 0);
        Grid.SetColumn(_surfaceView.HeaderActionsHost, 1);
        titleBarGrid.Children.Add(titleStack);
        titleBarGrid.Children.Add(_surfaceView.HeaderActionsHost);
        TitleBarContent = titleBarGrid;

        Content = edgeToEdge
            ? (Control)_surfaceView
            : new Border
            {
                Padding = new Thickness(14, 6, 14, 14),
                Child = _surfaceView
            };

        Closed += (_, _) => _surfaceView.Dispose();
    }
}
