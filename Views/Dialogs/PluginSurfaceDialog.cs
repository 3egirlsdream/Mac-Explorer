using System.Globalization;
using System.Text.Json;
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
/// Standalone DialogWindow wrapper for A2UI v1 &amp; v2 Plugin Surfaces (`presentation: "dialog"`).
/// Honors flexible Min/Max/SizeToContent/ContentPadding/HideHeader constraints from A2UI v2 schemas.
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
        : this(session, invocation, SurfaceV1ToV2Adapter.ConvertSchema(initial), ownsSession, token, transientAuthorizedRoots)
    {
    }

    public PluginSurfaceDialog(
        PluginSession session,
        PluginInvocation invocation,
        PluginSurfaceV2Schema initial,
        bool ownsSession,
        CancellationToken token,
        string[]? transientAuthorizedRoots = null)
    {
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = string.IsNullOrWhiteSpace(initial.Title) ? session.Manifest.Name : initial.Title;

        int minW = Math.Clamp(initial.MinWidth ?? 320, 220, 1600);
        int minH = Math.Clamp(initial.MinHeight ?? 220, 160, 1200);
        int maxW = Math.Clamp(initial.MaxWidth ?? 2400, minW, 3840);
        int maxH = Math.Clamp(initial.MaxHeight ?? 1800, minH, 2160);

        MinWidth = minW;
        MinHeight = minH;
        MaxWidth = maxW;
        MaxHeight = maxH;
        Width = Math.Clamp(initial.Width > 0 ? initial.Width : 960, minW, maxW);

        var stc = (initial.SizeToContent ?? "none").ToLowerInvariant();
        if (stc == "height")
        {
            SizeToContent = SizeToContent.Height;
        }
        else if (stc == "widthandheight")
        {
            SizeToContent = SizeToContent.WidthAndHeight;
        }
        else
        {
            SizeToContent = SizeToContent.Manual;
            Height = Math.Clamp(initial.Height > 0 ? initial.Height : 660, minH, maxH);
        }

        CanResize = initial.Resizable;
        bool edgeToEdge = initial.HideHeader || initial.Root?.Type is "pane" or "split_pane";
        ShowTitleBarDivider = initial.ShowTitleBarDivider ?? edgeToEdge;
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

        var padding = ParsePadding(initial.ContentPadding, edgeToEdge ? new Thickness(0) : new Thickness(14, 6, 14, 14));
        Content = padding == default
            ? (Control)_surfaceView
            : new Border { Padding = padding, Child = _surfaceView };

        Closed += (_, _) => _surfaceView.Dispose();
    }

    private static Thickness ParsePadding(string? raw, Thickness fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double[] nums = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        return nums.Length switch
        {
            1 => new Thickness(nums[0]),
            2 => new Thickness(nums[0], nums[1]),
            4 => new Thickness(nums[0], nums[1], nums[2], nums[3]),
            _ => fallback
        };
    }
}
