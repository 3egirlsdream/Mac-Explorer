using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Visual single-screen first-run onboarding dialog for configuring the left sidebar.
/// Returns true when the user asks to jump directly to Settings → Sidebar.
/// </summary>
internal sealed class SidebarOnboardingDialog : DialogWindow
{
    private readonly ISettingsService _settings;
    private readonly FileListViewModel? _viewModel;
    private readonly SidebarMiniPreviewControl _preview;
    private readonly List<(SidebarOnboardingPreset Preset, Border Card, Border RadioDot)> _presetCards = [];
    private SidebarOnboardingPreset _selectedPreset = SidebarOnboardingPreset.Recommended;
    private bool _persisted;

    internal SidebarOnboardingDialog(ISettingsService settings, FileListViewModel? viewModel = null)
    {
        _settings = settings;
        _viewModel = viewModel;

        Title = LocalizationText.Get("sidebar.onboarding.title");
        var titleBlock = new TextBlock { Text = Title, Classes = { "dialog-window-title" } };
        ToolTip.SetTip(titleBlock, Title);
        TitleBarContent = titleBlock;

        Width = 740;
        MinWidth = 600;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Styles.Add(new DialogSettingsStyles());

        _preview = new SidebarMiniPreviewControl
        {
            MinHeight = 320,
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var previewLabel = new TextBlock
        {
            Text = LocalizationText.Get("sidebar.settings.preview"),
            Classes = { "settings-section-title" },
            Margin = new Thickness(4, 0, 0, 4)
        };

        var leftPane = new StackPanel
        {
            Spacing = 6,
            Children = { previewLabel, _preview }
        };

        var headerTitle = new TextBlock
        {
            Text = LocalizationText.Get("sidebar.onboarding.title"),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold
        };
        headerTitle.Bind(TextBlock.ForegroundProperty, new DynamicResourceExtension("TextPrimaryBrush"));

        var headerSubtitle = new TextBlock
        {
            Text = LocalizationText.Get("sidebar.onboarding.subtitle"),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        };

        var headerStack = new StackPanel
        {
            Spacing = 4,
            Children = { headerTitle, headerSubtitle }
        };

        var presetsStack = new StackPanel { Spacing = 8 };
        presetsStack.Children.Add(BuildPresetCard(
            SidebarOnboardingPreset.Recommended,
            "sidebar.onboarding.preset_recommended",
            "sidebar.onboarding.preset_recommended_desc"));
        presetsStack.Children.Add(BuildPresetCard(
            SidebarOnboardingPreset.Minimal,
            "sidebar.onboarding.preset_minimal",
            "sidebar.onboarding.preset_minimal_desc"));
        presetsStack.Children.Add(BuildPresetCard(
            SidebarOnboardingPreset.Full,
            "sidebar.onboarding.preset_full",
            "sidebar.onboarding.preset_full_desc"));

        var tipsGroup = new Border
        {
            Classes = { "settings-group" },
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    BuildTipRow(Assets.Icons.Pin, "sidebar.onboarding.tip_pin_slot"),
                    BuildTipRow(Assets.Icons.ListTree, "sidebar.onboarding.tip_disk_tree"),
                    BuildTipRow(Assets.Icons.Eye, "sidebar.onboarding.tip_auto_hide")
                }
            }
        };

        var startButton = new AppButton
        {
            Name = "OnboardingStartButton",
            Content = LocalizationText.Get("sidebar.onboarding.btn_start"),
            Classes = { "secondary", "compact" }
        };
        startButton.Click += (_, _) => Finish(openSettings: false);

        var configureButton = new AppButton
        {
            Name = "OnboardingConfigureButton",
            Content = LocalizationText.Get("sidebar.onboarding.btn_configure"),
            Classes = { "primary", "compact" }
        };
        configureButton.Click += (_, _) => Finish(openSettings: true);

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 6, 0, 0),
            Children = { startButton, configureButton }
        };

        var rightPane = new StackPanel
        {
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Stretch,
            Children = { headerStack, presetsStack, tipsGroup, footer }
        };

        var bodyGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("236,*"),
            ColumnSpacing = 20,
            Margin = new Thickness(16),
            Children = { leftPane }
        };
        Grid.SetColumn(rightPane, 1);
        bodyGrid.Children.Add(rightPane);

        Content = bodyGrid;
        SelectPreset(SidebarOnboardingPreset.Recommended);

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Finish(openSettings: false);
                e.Handled = true;
            }
        };
        Closed += (_, _) =>
        {
            if (!_persisted)
                SidebarOnboardingService.MarkCompleted(_settings);
        };
        Opened += (_, _) => configureButton.Focus();
    }

    private Border BuildPresetCard(SidebarOnboardingPreset preset, string titleKey, string descKey)
    {
        var dot = new Border
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(999),
            VerticalAlignment = VerticalAlignment.Center
        };
        dot.Bind(BackgroundProperty, new DynamicResourceExtension("AccentBrush"));

        var radioRing = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = dot
        };
        radioRing.Bind(BorderBrushProperty, new DynamicResourceExtension("DialogDividerBrush"));

        var title = new TextBlock
        {
            Text = LocalizationText.Get(titleKey),
            Classes = { "settings-label" },
            FontWeight = FontWeight.SemiBold
        };
        var desc = new TextBlock
        {
            Text = LocalizationText.Get(descKey),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Children =
            {
                radioRing
            }
        };
        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Children = { title, desc } };
        Grid.SetColumn(textStack, 1);
        grid.Children.Add(textStack);

        var card = new Border
        {
            Name = $"PresetCard_{preset}",
            Classes = { "settings-group" },
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(1.5),
            Cursor = new Cursor(StandardCursorType.Hand),
            Focusable = true,
            Child = grid
        };
        AutomationProperties.SetName(card, LocalizationText.Get(titleKey));

        card.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
                SelectPreset(preset);
        };
        card.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space)
            {
                SelectPreset(preset);
                e.Handled = true;
            }
        };

        _presetCards.Add((preset, card, dot));
        return card;
    }

    private static Grid BuildTipRow(string iconData, string textKey)
    {
        var icon = new PathIcon
        {
            Data = Geometry.Parse(iconData),
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.Bind(ForegroundProperty, new DynamicResourceExtension("AccentBrush"));

        var text = new TextBlock
        {
            Text = LocalizationText.Get(textKey),
            Classes = { "settings-description" },
            VerticalAlignment = VerticalAlignment.Center
        };

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("18,*"),
            ColumnSpacing = 8,
            Children = { icon }
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private void SelectPreset(SidebarOnboardingPreset preset)
    {
        _selectedPreset = preset;
        foreach (var (itemPreset, card, dot) in _presetCards)
        {
            var selected = itemPreset == preset;
            dot.IsVisible = selected;
            if (selected)
                card.Bind(BorderBrushProperty, new DynamicResourceExtension("AccentBrush"));
            else
                card.BorderBrush = Brushes.Transparent;
        }
        _preview.Update(SidebarPreviewSnapshot.FromPreset(preset, _viewModel));
    }

    private void Finish(bool openSettings)
    {
        if (_persisted) return;
        _persisted = true;
        SidebarOnboardingService.ApplyPreset(_selectedPreset, _settings, _viewModel);
        SidebarOnboardingService.MarkCompleted(_settings);
        Close(openSettings);
    }
}
