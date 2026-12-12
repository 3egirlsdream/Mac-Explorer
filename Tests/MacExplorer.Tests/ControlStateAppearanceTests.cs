using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Smoke", "UI")]
[Trait("Area", "ControlAppearance")]
public sealed class ControlStateAppearanceTests
{
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompactToggleSwitchKeepsCoordinatedTrackAndKnobAcrossStates(bool dark)
    {
        var offSwitch = new ToggleSwitch { Classes = { "compact" }, IsChecked = false };
        var onSwitch = new ToggleSwitch { Classes = { "compact" }, IsChecked = true };
        var disabledSwitch = new ToggleSwitch { Classes = { "compact" }, IsChecked = false, IsEnabled = false };
        var window = CreateThemedWindow(new StackPanel { Spacing = 12, Margin = new Thickness(16), Children = { offSwitch, onSwitch, disabledSwitch } }, dark);
        try
        {
            var offTrack = offSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "OuterBorder");
            var offKnob = offSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SwitchKnob");
            offTrack.Transitions = null;

            AssertResourceColor(window, "SwitchTrackOffBrush", offTrack.Background);
            AssertResourceColor(window, "SwitchKnobBrush", offKnob.Background);
            Assert.NotEqual(Colors.Transparent, ColorOf(offTrack.Background));

            var offCenter = CenterIn(offSwitch, window);
            window.MouseMove(offCenter); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "SwitchTrackOffHoverBrush", offTrack.Background);
            AssertResourceColor(window, "SwitchKnobBrush", offKnob.Background);
            Assert.NotEqual(Colors.Transparent, ColorOf(offTrack.Background));
            Assert.NotEqual(Colors.Black, ColorOf(offKnob.Background));

            window.MouseDown(offCenter, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "SwitchTrackOffPressedBrush", offTrack.Background);
            AssertResourceColor(window, "SwitchKnobBrush", offKnob.Background);
            window.MouseUp(offCenter, MouseButton.Left);
            window.MouseMove(new Point(750, 630)); Dispatcher.UIThread.RunJobs();

            var onFill = onSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SwitchKnobBounds");
            var onKnob = onSwitch.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SwitchKnob");
            onFill.Transitions = null;

            Assert.Equal(1.0, onFill.Opacity, 2);
            AssertResourceColor(window, "SwitchTrackOnBrush", onFill.Background);
            AssertResourceColor(window, "SwitchKnobBrush", onKnob.Background);

            var onCenter = CenterIn(onSwitch, window);
            window.MouseMove(onCenter); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "SwitchTrackOnHoverBrush", onFill.Background);
            AssertResourceColor(window, "SwitchKnobBrush", onKnob.Background);

            window.MouseDown(onCenter, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "SwitchTrackOnPressedBrush", onFill.Background);
            AssertResourceColor(window, "SwitchKnobBrush", onKnob.Background);
            window.MouseUp(onCenter, MouseButton.Left);

            Assert.True(disabledSwitch.Opacity < 0.6);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckBoxAndRadioButtonKeepCoordinatedStatesWithoutFluentLeaks(bool dark)
    {
        var checkOff = new CheckBox { Content = "Unchecked", IsChecked = false };
        var checkOn = new CheckBox { Content = "Checked", IsChecked = true };
        var radioOff = new RadioButton { Content = "Option A", IsChecked = false, GroupName = "AuditA" };
        var radioOn = new RadioButton { Content = "Option B", IsChecked = true, GroupName = "AuditB" };
        var window = CreateThemedWindow(new StackPanel { Spacing = 10, Margin = new Thickness(16), Children = { checkOff, checkOn, radioOff, radioOn } }, dark);
        try
        {
            var checkOffRect = checkOff.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NormalRectangle");
            var checkOffLabel = checkOff.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            AssertResourceColor(window, "CheckBoxSurfaceBrush", checkOffRect.Background);
            AssertResourceColor(window, "TextPrimaryBrush", checkOffLabel.Foreground);

            var pt = CenterIn(checkOff, window);
            window.MouseMove(pt); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxSurfaceHoverBrush", checkOffRect.Background);
            AssertResourceColor(window, "TextPrimaryBrush", checkOffLabel.Foreground);

            window.MouseDown(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxSurfacePressedBrush", checkOffRect.Background);
            AssertResourceColor(window, "TextPrimaryBrush", checkOffLabel.Foreground);
            window.MouseUp(pt, MouseButton.Left);

            var checkOnRect = checkOn.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NormalRectangle");
            var checkOnGlyph = checkOn.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Single(p => p.Name == "CheckGlyph");
            var checkOnLabel = checkOn.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            AssertResourceColor(window, "InputCaretBrush", checkOnRect.Background);
            Assert.Equal(Colors.White, ColorOf(checkOnGlyph.Fill));
            AssertResourceColor(window, "TextPrimaryBrush", checkOnLabel.Foreground);

            pt = CenterIn(checkOn, window);
            window.MouseMove(pt); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxCheckedHoverBrush", checkOnRect.Background);
            Assert.Equal(Colors.White, ColorOf(checkOnGlyph.Fill));
            AssertResourceColor(window, "TextPrimaryBrush", checkOnLabel.Foreground);

            window.MouseDown(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxCheckedPressedBrush", checkOnRect.Background);
            window.MouseUp(pt, MouseButton.Left);

            var radioOffOuter = radioOff.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "OuterEllipse");
            var radioOffLabel = radioOff.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            AssertResourceColor(window, "CheckBoxSurfaceBrush", radioOffOuter.Fill);
            AssertResourceColor(window, "TextPrimaryBrush", radioOffLabel.Foreground);

            pt = CenterIn(radioOff, window);
            window.MouseMove(pt); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxSurfaceHoverBrush", radioOffOuter.Fill);
            AssertResourceColor(window, "TextPrimaryBrush", radioOffLabel.Foreground);

            window.MouseDown(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxSurfacePressedBrush", radioOffOuter.Fill);
            window.MouseUp(pt, MouseButton.Left);

            var radioOnOuter = radioOn.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "CheckOuterEllipse");
            var radioOnGlyph = radioOn.GetVisualDescendants().OfType<Ellipse>().Single(e => e.Name == "CheckGlyph");
            var radioOnLabel = radioOn.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            AssertResourceColor(window, "InputCaretBrush", radioOnOuter.Fill);
            Assert.Equal(Colors.White, ColorOf(radioOnGlyph.Fill));
            AssertResourceColor(window, "TextPrimaryBrush", radioOnLabel.Foreground);

            pt = CenterIn(radioOn, window);
            window.MouseMove(pt); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxCheckedHoverBrush", radioOnOuter.Fill);
            AssertResourceColor(window, "TextPrimaryBrush", radioOnLabel.Foreground);

            window.MouseDown(pt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "CheckBoxCheckedPressedBrush", radioOnOuter.Fill);
            window.MouseUp(pt, MouseButton.Left);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SliderListBoxTabItemNumericAndGhostButtonAvoidRawFluentDefaultColors(bool dark)
    {
        var slider = new Slider { Minimum = 0, Maximum = 100, Value = 50, Width = 180 };
        var numeric = new NumericUpDown { Classes = { "compact" }, Value = 4, Width = 120 };
        var numericPlain = new NumericUpDown { Value = 1920, Width = 128 };
        var list = new ListBox { ItemsSource = new[] { "One", "Two" }, SelectedIndex = 0, Width = 160, Height = 80 };
        var tabs = new TabControl { Width = 220, Height = 80 };
        var tab1 = new TabItem { Header = "First", IsSelected = true };
        var tab2 = new TabItem { Header = "Second" };
        tabs.Items.Add(tab1);
        tabs.Items.Add(tab2);
        var ghost = new AppButton { Content = "Ghost", Classes = { "ghost" } };
        var window = CreateThemedWindow(new StackPanel { Spacing = 10, Margin = new Thickness(16), Children = { slider, numeric, numericPlain, list, tabs, ghost } }, dark);
        try
        {
            var fluentBlue = Color.Parse("#FF0078D7");

            // Slider uses harmonious 4px rail + 16px white circular knob with themed fill.
            var rail = slider.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TrackBackground");
            var fill = slider.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "TrackFill");
            var knob = slider.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "SliderKnob");
            Assert.Equal(4, rail.Bounds.Height);
            Assert.Equal(4, fill.Bounds.Height);
            Assert.Equal(16, knob.Bounds.Width);
            Assert.Equal(16, knob.Bounds.Height);
            AssertResourceColor(window, "SliderTrackFill", rail.Background);
            AssertResourceColor(window, "SliderTrackValueFill", fill.Background);
            AssertResourceColor(window, "SliderThumbBrush", knob.Background);
            Assert.NotEqual(fluentBlue, ColorOf(fill.Background));

            // Plain NumericUpDown vertically centers its text inside the input area.
            var plainTextBox = numericPlain.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_TextBox");
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Center, plainTextBox.VerticalContentAlignment);
            var textPresenter = plainTextBox.GetVisualDescendants().OfType<TextPresenter>().Single();
            var presenterOrigin = textPresenter.TranslatePoint(default, numericPlain)!.Value;
            var presenterMidY = presenterOrigin.Y + textPresenter.Bounds.Height / 2;
            Assert.True(Math.Abs(presenterMidY - numericPlain.Bounds.Height / 2) <= 2.0,
                $"Plain NumericUpDown text center {presenterMidY:F2} deviated from control center {numericPlain.Bounds.Height / 2:F2}");

            // Compact NumericUpDown updates border on hover and keeps themed foreground.
            var numericSurface = numeric.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NumericSurface");
            AssertResourceColor(window, "BorderBrush", numericSurface.BorderBrush);
            window.MouseMove(CenterIn(numeric, window)); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "BorderHoverBrush", numericSurface.BorderBrush);

            // ListBoxItem hover & press use theme interaction brushes, never Fluent default blue.
            var secondRow = list.GetVisualDescendants().OfType<ListBoxItem>().Last();
            var secondCp = secondRow.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            var rowPt = CenterIn(secondRow, window);
            window.MouseMove(rowPt); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "InteractionHoverBrush", secondCp.Background);
            window.MouseDown(rowPt, MouseButton.Left); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "InteractionSelectedHoverBrush", secondCp.Background);
            Assert.NotEqual(fluentBlue, ColorOf(secondCp.Background));
            window.MouseUp(rowPt, MouseButton.Left);

            // TabItem selected pipe and hover use theme colors.
            var pipe = tab1.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_SelectedPipe");
            AssertResourceColor(window, "AccentBrush", pipe.Background);
            var tab2Root = tab2.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_LayoutRoot");
            window.MouseMove(CenterIn(tab2, window)); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "InteractionHoverBrush", tab2Root.Background);

            // Ghost button keeps TextPrimaryBrush foreground on hover instead of jumping to pure Black/White.
            var ghostCp = ghost.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_ContentPresenter");
            window.MouseMove(CenterIn(ghost, window)); Dispatcher.UIThread.RunJobs();
            AssertResourceColor(window, "InteractionHoverBrush", ghostCp.Background);
            AssertResourceColor(window, "TextPrimaryBrush", ghostCp.Foreground);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CompactToggleSwitchAppliesTemplateWhenComponentStylesAddedAfterContent()
    {
        var fluent = new FluentTheme();
        Application.Current!.Styles.Insert(0, fluent);
        var toggle = new ToggleSwitch { Classes = { "compact" }, IsChecked = false };
        var window = new Window { Width = 400, Height = 300, Content = toggle };
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(toggle.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "OuterBorder"));
            Assert.NotNull(toggle.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "PART_MovingKnobs"));
        }
        finally
        {
            window.Close();
            Application.Current.Styles.Remove(fluent);
        }
    }

    private static Window CreateThemedWindow(Control content, bool dark)
    {
        var window = new Window
        {
            Width = 760,
            Height = 640,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
        };
        window.Styles.Add(new FluentTheme());
        foreach (var file in new[] { "ThemeTokens", "Styles", "ComponentStyles", "HomeStyles" })
            window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri($"avares://MacExplorer/Assets/{file}.axaml")));
        window.Content = content;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static Point CenterIn(Control control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static Color ColorOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static void AssertResourceColor(Window window, string key, IBrush? actual)
    {
        Assert.True(window.TryFindResource(key, window.ActualThemeVariant, out var expected), $"Missing resource '{key}'.");
        Assert.Equal(ColorOf(expected as IBrush), ColorOf(actual));
    }
}
