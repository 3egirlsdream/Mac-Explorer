using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Views;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Thin DialogWindow wrapper rendering legacy read-only <see cref="PluginResultViewSchema"/>
/// through the unified A2UI v2 engine (no redundant bottom "Close" button).
/// </summary>
public sealed class PluginResultDialog : DialogWindow
{
    private readonly PluginSurfaceView _surfaceView;

    public PluginResultDialog(PluginResultViewSchema schema)
    {
        var surface = PluginResultSurfaceAdapter.BuildSurface(schema);

        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = surface.Title;
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = surface.Width;
        MinWidth = surface.MinWidth ?? 380;
        MaxWidth = surface.MaxWidth ?? 640;
        MaxHeight = surface.MaxHeight ?? 640;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowTitleBarDivider = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        _surfaceView = PluginSurfaceView.CreateLocal(surface);
        Content = new Border
        {
            Padding = new Thickness(16, 12, 16, 16),
            Child = _surfaceView
        };

        Closed += (_, _) => _surfaceView.Dispose();
    }
}
