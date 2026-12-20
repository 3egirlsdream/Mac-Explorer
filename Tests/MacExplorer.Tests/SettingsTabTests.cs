using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Settings")]
public sealed class SettingsTabTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public void AboutAndUpdatesIsLastTabAndBuildsGitHubIssueWithLogs()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-about-");
        var previousServices = App.Services;
        using var provider = new ServiceCollection()
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var launcher = new RecordingLauncher();
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var dialog = new SettingsDialog(
            new AppUpdateTests.DefaultAppServiceStub(),
            settings,
            new AppUpdateTests.ThemeServiceStub(),
            new AppUpdateTests.TypographyServiceStub(),
            new AppUpdateTests.OpenWithAppServiceStub(),
            new StubUpdateService("2.0.23"),
            localizationService: language,
            launcher: launcher)
        {
            Width = 900,
            Height = 680
        };

        try
        {
            dialog.Show();
            var tabs = dialog.FindControl<TabControl>("SettingsTabs")!;
            var pages = tabs.Items.OfType<LazyTabItem>().ToArray();

            // About & Updates must be the very last tab.
            Assert.Equal("about", pages[^1].PageKey);
            Assert.Equal(
                ["general", "appearance", "display", "sidebar", "files", "search", "openwith", "integrations", "plugins", "copilot", "shortcuts", "about"],
                pages.Select(p => p.PageKey).ToArray());

            dialog.ShowAbout();
            Dispatcher.UIThread.RunJobs();

            var preview = dialog.FindControl<TextBox>("IssueReportPreviewBox")!;
            Assert.True(preview.IsReadOnly);
            Assert.False(ScrollViewer.GetAllowAutoHide(preview));
            Assert.Contains("## 环境", preview.Text);
            Assert.Contains("2.0.23", preview.Text);
            Assert.Contains("## 设置", preview.Text);
            Assert.Contains("## 最近日志", preview.Text);

            // Accordion header must auto-size tall enough for both title and subtitle without clipping.
            dialog.UpdateLayout();
            var toggleButton = dialog.FindControl<Button>("IssueReportToggleButton")!;
            Assert.True(double.IsNaN(toggleButton.Height));
            Assert.True(toggleButton.Bounds.Height >= 56, $"Header height {toggleButton.Bounds.Height:F1} clipped two-line content");
            Assert.Contains("expanded", toggleButton.Classes);
            Assert.Equal(new CornerRadius(10, 10, 0, 0), toggleButton.CornerRadius);

            // Collapsing updates classes and restores full rounded corners; re-expanding restores top-only corners.
            toggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();
            Assert.DoesNotContain("expanded", toggleButton.Classes);
            Assert.Equal(new CornerRadius(10), toggleButton.CornerRadius);
            Assert.False(dialog.FindControl<Border>("IssueReportBody")!.IsVisible);

            toggleButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();
            Assert.Contains("expanded", toggleButton.Classes);
            Assert.True(dialog.FindControl<Border>("IssueReportBody")!.IsVisible);

            // Primary submit action sits to the right of secondary actions.
            var copyButton = dialog.FindControl<Button>("CopyIssueReportButton")!;
            var submitButton = dialog.FindControl<Button>("FeedbackButton")!;
            Assert.True(RightEdgeX(submitButton, dialog) > RightEdgeX(copyButton, dialog));

            var includeLogs = dialog.FindControl<CheckBox>("IncludeLogsCheckBox")!;
            includeLogs.IsChecked = false;
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("## 最近日志", preview.Text);

            includeLogs.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("## 最近日志", preview.Text);

            submitButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var launched = Assert.Single(launcher.LaunchedUris);
            Assert.StartsWith(IssueReportService.GitHubNewIssueBaseUrl + "?body=", launched.AbsoluteUri);
        }
        finally
        {
            dialog.Close();
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task SettingsTabRendersFullBleedInWorkspaceAndSupportsTargetPageNavigation()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-tab-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        using var fileList = CreateViewModel(new FakeFileService(root.FullName));
        using var tab = new ExplorerTabViewModel(fileList);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var window = new Window { Width = 1100, Height = 720, Content = workspace };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            await fileList.NavigateToAsync(VirtualPath.Settings);
            Dispatcher.UIThread.RunJobs();

            Assert.True(fileList.IsSettingsPage);
            Assert.Equal(Assets.Icons.Settings, fileList.CurrentLocationIcon);

            var sidebarSplit = workspace.FindControl<SplitView>("SidebarSplitView")!;
            var settingsHost = workspace.FindControl<ContentControl>("SettingsViewHost")!;
            Assert.False(sidebarSplit.IsVisible);
            Assert.True(settingsHost.IsVisible);
            var settingsView = Assert.IsType<SettingsView>(settingsHost.Content);
            var settingsTabs = settingsView.FindControl<TabControl>("SettingsTabs")!;
            Assert.Contains("in-tab", settingsTabs.Classes);

            fileList.RequestSettingsTarget("about");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("about", Assert.IsType<LazyTabItem>(settingsTabs.SelectedItem).PageKey);

            fileList.GoHome();
            Dispatcher.UIThread.RunJobs();
            Assert.False(fileList.IsSettingsPage);
            Assert.True(sidebarSplit.IsVisible);
            Assert.False(settingsHost.IsVisible);
        }
        finally
        {
            window.Close();
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void GeneralPageControlsAlignRightEdgeAndCenterVertically()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-align-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        var settingsView = new SettingsView();
        var window = new Window { Width = 1100, Height = 760, Content = settingsView };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsTabs = settingsView.FindControl<TabControl>("SettingsTabs")!;
            var brandHeader = settingsTabs.GetVisualDescendants().OfType<Grid>().FirstOrDefault(g => g.Name == "PART_SettingsBrandHeader");
            Assert.NotNull(brandHeader);
            Assert.False(brandHeader!.IsVisible);

            var navRail = settingsTabs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_NavRail");
            Assert.Equal(new Thickness(12, 12, 8, 12), navRail.Margin);
            Assert.Equal(new CornerRadius(12), navRail.CornerRadius);
            Assert.Equal(new Thickness(0), navRail.BorderThickness);
            Assert.False(navRail.ClipToBounds);
            Assert.True(navRail.BoxShadow.Count > 0);
            foreach (var shadow in navRail.BoxShadow)
            {
                Assert.Equal(0, shadow.OffsetX);
                Assert.Equal(0, shadow.OffsetY);
            }

            var firstGroup = settingsView.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("settings-group"));
            Assert.Equal(new Thickness(0), firstGroup.BorderThickness);
            Assert.False(firstGroup.ClipToBounds);
            Assert.True(firstGroup.BoxShadow.Count > 0);
            foreach (var shadow in firstGroup.BoxShadow)
            {
                Assert.Equal(0, shadow.OffsetX);
                Assert.Equal(0, shadow.OffsetY);
            }

            var photoStatus = settingsView.FindControl<TextBlock>("PhotoLocationStatus")!;
            Assert.True(string.IsNullOrEmpty(photoStatus.Text));
            Assert.False(photoStatus.IsVisible);

            var aiAnalysisRow = settingsView.FindControl<Border>("AiAnalysisRow")!;
            var privacySection = settingsView.FindControl<StackPanel>("PrivacySection")!;
            var onnxComponentRow = settingsView.FindControl<Border>("OnnxComponentRow")!;
            var aiSupported = ViewModels.AiViewModel.IsSupportedOnCurrentPlatform;
            Assert.Equal(aiSupported, aiAnalysisRow.IsVisible);
            Assert.Equal(!OperatingSystem.IsWindows(), privacySection.IsVisible);
            Assert.False(onnxComponentRow.IsVisible);

            var rightControls = new List<Control>
            {
                settingsView.FindControl<Control>("LanguageCombo")!,
                settingsView.FindControl<Control>("DefaultManagerToggle")!,
                settingsView.FindControl<Control>("RestoreFolderTabsToggle")!,
                settingsView.FindControl<Control>("OptimizeDatabaseButton")!
            };
            if (aiSupported)
                rightControls.Insert(2, settingsView.FindControl<Control>("AiAnalysisToggle")!);
            if (!OperatingSystem.IsWindows())
                rightControls.Insert(rightControls.Count - 1, settingsView.FindControl<Control>("PhotoLocationToggle")!);

            var expectedRight = RightEdgeX(rightControls[0], settingsView);
            foreach (var control in rightControls)
            {
                Assert.True(control.IsVisible, $"{control.Name} should be visible");
                if (control is ToggleSwitch toggle)
                {
                    Assert.InRange(toggle.Bounds.Width, 35.5, 36.5);
                    Assert.InRange(toggle.Bounds.Height, 19.5, 20.5);
                    var outerBorder = toggle.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "OuterBorder");
                    var outerTopLeft = outerBorder.TranslatePoint(new Point(0, 0), toggle)!.Value;
                    var outerBottomRight = outerBorder.TranslatePoint(new Point(outerBorder.Bounds.Width, outerBorder.Bounds.Height), toggle)!.Value;
                    Assert.True(outerTopLeft.Y >= -0.5 && outerBottomRight.Y <= toggle.Bounds.Height + 0.5,
                        $"{control.Name} OuterBorder vertically clipped: top={outerTopLeft.Y:F2}, bottom={outerBottomRight.Y:F2}, toggleH={toggle.Bounds.Height:F2}");
                    var movingKnobs = toggle.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "PART_MovingKnobs");
                    var knobTopLeft = movingKnobs.TranslatePoint(new Point(0, 0), toggle)!.Value;
                    var knobBottomRight = movingKnobs.TranslatePoint(new Point(movingKnobs.Bounds.Width, movingKnobs.Bounds.Height), toggle)!.Value;
                    Assert.True(knobTopLeft.Y >= -0.5 && knobBottomRight.Y <= toggle.Bounds.Height + 0.5,
                        $"{control.Name} knob vertically clipped: top={knobTopLeft.Y:F2}, bottom={knobBottomRight.Y:F2}, toggleH={toggle.Bounds.Height:F2}");
                    var trackRight = RightEdgeX(outerBorder, settingsView);
                    Assert.True(Math.Abs(trackRight - expectedRight) <= 1.0,
                        $"{control.Name} OuterBorder right edge {trackRight:F2} deviated from expected {expectedRight:F2}");
                }

                var right = RightEdgeX(control, settingsView);
                Assert.True(Math.Abs(right - expectedRight) <= 1.0,
                    $"{control.Name} right edge {right:F2} deviated from expected {expectedRight:F2}");

                var rowGrid = Assert.IsType<Grid>(control.Parent);
                var leftControl = rowGrid.Children.OfType<Control>().First(c => Grid.GetColumn(c) == 0);
                var leftMidY = leftControl.Bounds.Y + leftControl.Bounds.Height / 2;
                var rightMidY = control.Bounds.Y + control.Bounds.Height / 2;
                Assert.True(Math.Abs(leftMidY - rightMidY) <= 1.5,
                    $"{control.Name} vertical center {rightMidY:F2} deviated from left content center {leftMidY:F2}");
            }
        }
        finally
        {
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void OpenWithCardHugsContentAndAlignsToggles()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-openwith-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var openWith = new TwoItemOpenWithStub();
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(openWith)
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        var settingsView = new SettingsView();
        var window = new Window { Width = 1100, Height = 760, Content = settingsView };
        try
        {
            window.Show();
            settingsView.SelectPage("openwith");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var card = settingsView.FindControl<Border>("ConfiguredAppsCard")!;
            var panel = settingsView.FindControl<StackPanel>("ConfiguredAppsPanel")!;
            Assert.Equal(2, panel.Children.Count);
            // Card height must hug its 2 rows instead of stretching across the 760px window.
            Assert.InRange(card.Bounds.Height, 90, 220);

            var toggles = panel.GetVisualDescendants().OfType<ToggleSwitch>().ToArray();
            Assert.Equal(2, toggles.Length);
            var right0 = RightEdgeX(toggles[0], settingsView);
            var right1 = RightEdgeX(toggles[1], settingsView);
            Assert.True(Math.Abs(right0 - right1) <= 1.0,
                $"Built-in toggle right edge {right0:F2} did not align with custom toggle right edge {right1:F2}");
        }
        finally
        {
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SettingsTabAdaptsToBackgroundThemeWhileKeepingDialogsOpaque(bool dark)
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-bg-theme-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var backgroundService = new BackgroundThemeService(settings, Path.Combine(root.FullName, "bg"));
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(backgroundService)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        var settingsView = new SettingsView();
        var dialogHost = new DialogHost();
        var host = new Grid { Children = { settingsView, dialogHost } };
        var window = new AppWindow
        {
            Width = 1100,
            Height = 760,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
            Content = host
        };
        var standaloneDialog = new SettingsDialog(
            new AppUpdateTests.DefaultAppServiceStub(),
            settings,
            new AppUpdateTests.ThemeServiceStub(),
            new AppUpdateTests.TypographyServiceStub(),
            new AppUpdateTests.OpenWithAppServiceStub(),
            new StubUpdateService("2.0.23"),
            localizationService: language)
        {
            Width = 900,
            Height = 680,
            RequestedThemeVariant = window.RequestedThemeVariant
        };
        using var windowTheme = new WindowBackgroundTheme(window, backgroundService);
        try
        {
            window.Show();
            standaloneDialog.Show(window);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            standaloneDialog.UpdateLayout();

            var settingsTabs = settingsView.FindControl<TabControl>("SettingsTabs")!;
            var shellRoot = settingsTabs.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "PART_ShellRoot");
            var navRail = settingsTabs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_NavRail");
            var group = settingsView.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("settings-group"));
            var divider = settingsView.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("settings-divider"));
            var dialogCard = dialogHost.FindControl<Border>("DialogCard")!;

            var standaloneTabs = standaloneDialog.FindControl<TabControl>("SettingsTabs")!;
            var standaloneRoot = standaloneTabs.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "PART_ShellRoot");
            var standaloneRail = standaloneTabs.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_NavRail");
            var standaloneGroup = standaloneDialog.View.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("settings-group"));

            var defaultRootColor = Assert.IsAssignableFrom<ISolidColorBrush>(shellRoot.Background).Color;
            var defaultRailColor = Assert.IsAssignableFrom<ISolidColorBrush>(navRail.Background).Color;
            var defaultGroupColor = Assert.IsAssignableFrom<ISolidColorBrush>(group.Background).Color;
            var defaultDividerColor = Assert.IsAssignableFrom<ISolidColorBrush>(divider.BorderBrush).Color;
            Assert.Equal((byte)255, defaultRootColor.A);
            Assert.Equal((byte)255, defaultRailColor.A);
            Assert.Equal((byte)255, defaultGroupColor.A);

            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnFrameChanged() { if (windowTheme.IsActive) rendered.TrySetResult(); }
            windowTheme.FrameChanged += OnFrameChanged;
            try
            {
                await backgroundService.SelectPresetAsync("cyber-hud");
                await rendered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            }
            finally { windowTheme.FrameChanged -= OnFrameChanged; }
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("background-themed", window.Classes);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(shellRoot.Background).Color);
            var expectedCard = Color.Parse(dark ? "#CC20232A" : "#CCFFFFFF");
            var expectedDivider = Color.Parse(dark ? "#24FFFFFF" : "#18000000");
            Assert.Equal(expectedCard, Assert.IsAssignableFrom<ISolidColorBrush>(navRail.Background).Color);
            Assert.Equal(expectedCard, Assert.IsAssignableFrom<ISolidColorBrush>(group.Background).Color);
            Assert.Equal(expectedDivider, Assert.IsAssignableFrom<ISolidColorBrush>(divider.BorderBrush).Color);

            // In-window modal DialogHost and standalone SettingsDialog must stay opaque.
            Assert.Equal((byte)255, Assert.IsAssignableFrom<ISolidColorBrush>(dialogCard.Background).Color.A);
            Assert.Equal(defaultRootColor, Assert.IsAssignableFrom<ISolidColorBrush>(standaloneRoot.Background).Color);
            Assert.Equal(defaultRailColor, Assert.IsAssignableFrom<ISolidColorBrush>(standaloneRail.Background).Color);
            Assert.Equal(defaultGroupColor, Assert.IsAssignableFrom<ISolidColorBrush>(standaloneGroup.Background).Color);

            // Disabling the background theme restores all settings surfaces cleanly.
            backgroundService.Update(false, 20);
            await Task.Delay(250, TestContext.Current.CancellationToken);
            Dispatcher.UIThread.RunJobs();

            Assert.DoesNotContain("background-themed", window.Classes);
            Assert.Equal(defaultRootColor, Assert.IsAssignableFrom<ISolidColorBrush>(shellRoot.Background).Color);
            Assert.Equal(defaultRailColor, Assert.IsAssignableFrom<ISolidColorBrush>(navRail.Background).Color);
            Assert.Equal(defaultGroupColor, Assert.IsAssignableFrom<ISolidColorBrush>(group.Background).Color);
            Assert.Equal(defaultDividerColor, Assert.IsAssignableFrom<ISolidColorBrush>(divider.BorderBrush).Color);
        }
        finally
        {
            standaloneDialog.Close();
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void PluginsDiscoverPageAlignsMetricsFilterBarAndCardFooter()
    {
        if (OperatingSystem.IsMacOS())
            MacExplorer.Platforms.MacOS.MacFontLifetime.Prepare();

        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-plugins-align-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var pluginStore = new PluginStore(Path.Combine(root.FullName, "plugins"));
        var pluginManager = new PluginManager(Path.Combine(root.FullName, "work"), pluginStore);

        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(pluginManager)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        var buttonStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ButtonStyles.axaml"));
        var baseStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        Application.Current!.Styles.Add(buttonStyles);
        Application.Current!.Styles.Add(baseStyles);

        var settingsView = new SettingsView();
        var window = new AppWindow
        {
            Width = 1100,
            Height = 820,
            RequestedThemeVariant = ThemeVariant.Light,
            Content = settingsView
        };

        try
        {
            window.Show();
            settingsView.SelectPage("plugins");
            Dispatcher.UIThread.RunJobs();

            var manifest = new PluginManifest
            {
                Id = "com.macexplorer.watermark",
                Name = "轻影水印",
                Version = "2.0.1",
                Developer = PluginMarketClient.OfficialCommunityName,
                Category = "media",
                Summary = "使用轻影（Watermark）模板为选中的照片批量生成带相机边框与 EXIF 参数的水印新图。"
            };
            var item = new PluginMarketItem(
                Manifest: manifest,
                DownloadUrl: "https://example.com/watermark.mexplug",
                Size: 64 * 1024,
                Sha256: "abc",
                PublisherName: PluginMarketClient.OfficialCommunityName,
                IsOfficial: true,
                Verified: true,
                ReviewStatus: "official",
                Category: "media",
                Summary: manifest.Summary,
                InstallCount: 1,
                WeeklyInstallCount: 1,
                LikeCount: 1,
                Liked: false,
                IsFeatured: true);
            var discover = new PluginMarketDiscoverResponse(
                WeekDate: "2026-12-16",
                Featured: item,
                TopUsed: [item],
                TopLiked: [item],
                Categories: [new PluginMarketCategoryCount("all", 1), new PluginMarketCategoryCount("media", 1)],
                TotalCount: 1);

            settingsView.SetPluginMarketSnapshotForTest(pluginManager, discover, [item]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var pluginRows = settingsView.FindControl<StackPanel>("PluginRows")!;

            // 1. Search bar tools share a uniform 28px height and align vertically.
            var searchBox = pluginRows.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input"));
            var searchBtn = pluginRows.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, LocalizationText.Get("搜索")));
            var refreshBtn = pluginRows.GetVisualDescendants().OfType<Button>().Single(b => ToolTip.GetTip(b) is string s && s == LocalizationText.Get("刷新"));
            Assert.Equal(28, searchBox.Bounds.Height, precision: 1);
            Assert.Equal(28, searchBtn.Bounds.Height, precision: 1);
            Assert.Equal(28, refreshBtn.Bounds.Height, precision: 1);
            Assert.Equal(28, refreshBtn.Bounds.Width, precision: 1);
            Assert.InRange(Math.Abs(CenterY(searchBox, window) - CenterY(searchBtn, window)), 0, 0.5);
            Assert.InRange(Math.Abs(CenterY(searchBox, window) - CenterY(refreshBtn, window)), 0, 0.5);

            // 2. Hero metrics (1 / 图片与音视频 / v2.0.1 and 在用 / 类型 / 版本) align on exact shared rows.
            var metricVal1 = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "1" && t.FontSize == 15);
            var metricValCat = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "图片与音视频" && t.FontSize == 15);
            var metricValVer = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "v2.0.1" && t.FontSize == 15);
            var metricLbl1 = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "在用");
            var metricLblCat = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "类型");
            var metricLblVer = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "版本");

            Assert.InRange(Math.Abs(CenterY(metricVal1, window) - CenterY(metricValCat, window)), 0, 0.5);
            Assert.InRange(Math.Abs(CenterY(metricVal1, window) - CenterY(metricValVer, window)), 0, 0.5);
            Assert.InRange(Math.Abs(TopY(metricLbl1, window) - TopY(metricLblCat, window)), 0, 0.5);
            Assert.InRange(Math.Abs(TopY(metricLbl1, window) - TopY(metricLblVer, window)), 0, 0.5);

            // 3. Title link buttons shrink-wrap text instead of inheriting 28px Button.compact height.
            var titleLinks = pluginRows.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("plugin-title-link")).ToArray();
            Assert.NotEmpty(titleLinks);
            Assert.All(titleLinks, b => Assert.InRange(b.Bounds.Height, 16, 22));

            // 4. Filter chips and ComboBoxes share 28px height and align vertically.
            var categoryChips = pluginRows.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("plugin-category-chip")).ToArray();
            var filterCombos = pluginRows.GetVisualDescendants().OfType<ComboBox>().Where(c => c.Classes.Contains("plugin-filter-combo")).ToArray();
            Assert.NotEmpty(categoryChips);
            Assert.Equal(2, filterCombos.Length);
            Assert.All(categoryChips, c => Assert.Equal(28, c.Bounds.Height, precision: 1));
            Assert.All(filterCombos, c => Assert.Equal(28, c.Bounds.Height, precision: 1));
            Assert.InRange(Math.Abs(CenterY(categoryChips[0], window) - CenterY(filterCombos[0], window)), 0, 0.5);

            // 5. Card footer meta row: category, people icon+count, heart like button, version, details align cleanly.
            var peopleIcon = pluginRows.GetVisualDescendants().OfType<PathIcon>().First(p => p.Classes.Contains("plugin-meta-icon") && p.Width == 12);
            Assert.DoesNotContain("settings-nav-icon", peopleIcon.Classes);
            var cardFooterCat = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "图片与音视频" && t.FontSize == 11);
            var cardFooterVer = pluginRows.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "v2.0.1" && t.FontSize == 11);
            var inlineActions = pluginRows.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("plugin-inline-action")).ToArray();
            Assert.Equal(2, inlineActions.Length);

            var footerCenter = CenterY(cardFooterCat, window);
            Assert.InRange(Math.Abs(CenterY(peopleIcon, window) - footerCenter), 0, 0.5);
            Assert.InRange(Math.Abs(CenterY(cardFooterVer, window) - footerCenter), 0, 0.5);
            Assert.InRange(Math.Abs(CenterY(inlineActions[0], window) - footerCenter), 0, 0.5);
            Assert.InRange(Math.Abs(CenterY(inlineActions[1], window) - footerCenter), 0, 0.5);

            // 6. AppWindow inherits FontFamilyUi so Latin/digit text matches button & CJK baseline.
            Assert.Equal("System Font", window.FontFamily.Name);

            // Partial updates touch only the section whose data changed; a refresh with identical data rebuilds nothing.
            var weekHeaderBefore = pluginRows.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "本周精选");
            var listManifest = new PluginManifest
            {
                Id = "com.macexplorer.list-only",
                Name = "仅列表插件",
                Version = "1.0.0",
                ApiVersion = 3,
                Category = "dev",
                Summary = "只出现在主列表中，用于检查局部刷新。"
            };
            var listItem = new PluginMarketItem(
                Manifest: listManifest,
                DownloadUrl: "https://example.com/list-only.mexplug",
                Size: 1024,
                Sha256: new string('b', 64),
                Category: "dev",
                Summary: listManifest.Summary,
                InstallCount: 2,
                LikeCount: 1);

            settingsView.SetPluginMarketListSnapshotForTest(pluginManager, [listItem], discover.Categories, total: 1);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var searchBoxAfterList = pluginRows.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input"));
            Assert.Same(searchBox, searchBoxAfterList);
            Assert.Same(weekHeaderBefore, pluginRows.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "本周精选"));
            var listName = pluginRows.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "仅列表插件");

            var updatedManifest = new PluginManifest
            {
                Id = "com.macexplorer.featured-updated",
                Name = "精选更新插件",
                Version = "2.0.0",
                ApiVersion = 3,
                Category = "media",
                Summary = "只替换精选和榜单区域。"
            };
            var updatedFeatured = new PluginMarketItem(
                Manifest: updatedManifest,
                DownloadUrl: "https://example.com/featured-updated.mexplug",
                Size: 2048,
                Sha256: new string('c', 64),
                Category: "media",
                Summary: updatedManifest.Summary,
                InstallCount: 3,
                LikeCount: 2,
                IsFeatured: true);
            var updatedDiscover = new PluginMarketDiscoverResponse(
                discover.WeekDate,
                updatedFeatured,
                [updatedFeatured],
                [updatedFeatured],
                discover.Categories,
                2);

            settingsView.SetPluginMarketDiscoverSnapshotForTest(pluginManager, updatedDiscover);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Contains(listName, pluginRows.GetVisualDescendants().OfType<TextBlock>());
            Assert.Same(searchBox, pluginRows.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input")));
            Assert.Contains(pluginRows.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "精选更新插件");

            var listItemCopy = listItem with { };
            var updatedDiscoverCopy = new PluginMarketDiscoverResponse(
                updatedDiscover.WeekDate,
                updatedFeatured with { },
                [updatedFeatured with { }],
                [updatedFeatured with { }],
                updatedDiscover.Categories,
                updatedDiscover.TotalCount);
            settingsView.SetPluginMarketSnapshotForTest(pluginManager, updatedDiscoverCopy, [listItemCopy]);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Contains(listName, pluginRows.GetVisualDescendants().OfType<TextBlock>());
            Assert.Same(searchBox, pluginRows.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input")));
        }
        finally
        {
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(baseStyles);
            Application.Current!.Styles.Remove(buttonStyles);
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task PluginToggleUpdatesOnlyItsCardWithoutReinitializingSwitches()
    {
        if (OperatingSystem.IsMacOS())
            MacExplorer.Platforms.MacOS.MacFontLifetime.Prepare();

        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-plugin-toggle-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var pluginStore = new PluginStore(
            builtInRoot: Path.Combine(root.FullName, "builtin"),
            legacyBuiltInConversionDir: Path.Combine(root.FullName, "legacy"),
            installedRoot: Path.Combine(root.FullName, "installed"),
            dataRoot: Path.Combine(root.FullName, "data"),
            storage: new PluginStorageService(Path.Combine(root.FullName, "plugins.db")));
        var pluginManager = new PluginManager(Path.Combine(root.FullName, "work"), pluginStore);
        var fixtureRoot = Path.Combine(
            PluginTestEnvironment.Repository,
            "Tests",
            "MacExplorer.Tests",
            "Fixtures",
            "Plugins");
        await pluginManager.InstallAsync(
            Path.Combine(fixtureRoot, "com.macexplorer.image-compare.mexplug"),
            "local");
        await pluginManager.InstallAsync(
            Path.Combine(fixtureRoot, "com.macexplorer.svn-workspace.mexplug"),
            "local");

        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(pluginManager)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        var buttonStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ButtonStyles.axaml"));
        var baseStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        Application.Current!.Styles.Add(buttonStyles);
        Application.Current!.Styles.Add(baseStyles);

        var pendingMarket = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new AsyncStubHttpHandler(_ => pendingMarket.Task));
        var market = new PluginMarketClient(http, "http://127.0.0.1/api/PluginMarket/");
        var settingsView = new SettingsView();
        settingsView.ConfigurePluginMarketForTest(pluginManager, market);
        var window = new AppWindow
        {
            Width = 1100,
            Height = 820,
            RequestedThemeVariant = ThemeVariant.Light,
            Content = settingsView
        };

        try
        {
            window.Show();
            settingsView.SelectPage("plugins");
            var installedLabel = LocalizationText.Get("plugins.tab.installed");
            var installedTab = await WaitForVisualAsync<Button>(
                window,
                button => button.Classes.Contains("segment-btn") &&
                          button.Content is string label &&
                          label.StartsWith(installedLabel, StringComparison.Ordinal) &&
                          label.Contains("(2)", StringComparison.Ordinal),
                "已安装插件页签");
            installedTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var pluginRows = settingsView.FindControl<StackPanel>("PluginRows")!;
            installedTab = pluginRows.GetVisualDescendants().OfType<Button>().Single(
                button => button.Classes.Contains("segment-btn") &&
                          button.Classes.Contains("active") &&
                          button.Content is string label &&
                          label.StartsWith(installedLabel, StringComparison.Ordinal));
            var imageCard = FindPluginCard(pluginRows, "图片重叠对比");
            var svnCard = FindPluginCard(pluginRows, "SVN 版本控制");
            var imageToggle = imageCard.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            var svnToggle = svnCard.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            var footer = pluginRows.GetVisualDescendants().OfType<Border>().Single(
                border => border.Classes.Contains("settings-group") &&
                          border.GetVisualDescendants().OfType<TextBlock>().Any(
                              text => text.Text == "已有想装的插件包，或想自己开发插件？"));
            var otherToggleChanges = 0;
            svnToggle.IsCheckedChanged += (_, _) => otherToggleChanges++;

            imageToggle.IsChecked = false;
            await WaitForConditionAsync(
                () => !pluginManager.Plugins.Single(p => p.Manifest.Id == "com.macexplorer.image-compare").Enabled,
                "图片插件未完成禁用");
            await WaitForConditionAsync(
                () => FindPluginCard(pluginRows, "图片重叠对比")
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(text => text.Text?.EndsWith("已禁用", StringComparison.Ordinal) == true),
                "图片插件卡片未刷新禁用状态");

            Assert.Same(imageCard, FindPluginCard(pluginRows, "图片重叠对比"));
            Assert.Same(svnCard, FindPluginCard(pluginRows, "SVN 版本控制"));
            Assert.Same(imageToggle, imageCard.GetVisualDescendants().OfType<ToggleSwitch>().Single());
            Assert.Same(svnToggle, svnCard.GetVisualDescendants().OfType<ToggleSwitch>().Single());
            Assert.False(imageToggle.IsChecked);
            Assert.True(svnToggle.IsChecked);
            Assert.Equal(0, otherToggleChanges);
            Assert.Same(installedTab, pluginRows.GetVisualDescendants().OfType<Button>().Single(
                button => button.Classes.Contains("segment-btn") &&
                          button.Content is string label &&
                          label.StartsWith(installedLabel, StringComparison.Ordinal)));
            Assert.Same(footer, pluginRows.GetVisualDescendants().OfType<Border>().Single(
                border => border.Classes.Contains("settings-group") &&
                          border.GetVisualDescendants().OfType<TextBlock>().Any(
                              text => text.Text == "已有想装的插件包，或想自己开发插件？")));

            imageToggle.IsChecked = true;
            await WaitForConditionAsync(
                () => pluginManager.Plugins.Single(p => p.Manifest.Id == "com.macexplorer.image-compare").Enabled,
                "图片插件未完成启用");
            await WaitForConditionAsync(
                () => FindPluginCard(pluginRows, "图片重叠对比")
                    .GetVisualDescendants()
                    .OfType<TextBlock>()
                    .Any(text => text.Text?.EndsWith("已启用", StringComparison.Ordinal) == true),
                "图片插件卡片未刷新启用状态");

            Assert.Same(imageCard, FindPluginCard(pluginRows, "图片重叠对比"));
            Assert.Same(svnCard, FindPluginCard(pluginRows, "SVN 版本控制"));
            Assert.Same(imageToggle, imageCard.GetVisualDescendants().OfType<ToggleSwitch>().Single());
            Assert.Same(svnToggle, svnCard.GetVisualDescendants().OfType<ToggleSwitch>().Single());
            Assert.True(imageToggle.IsChecked);
            Assert.True(svnToggle.IsChecked);
            Assert.Equal(0, otherToggleChanges);
        }
        finally
        {
            pendingMarket.TrySetCanceled();
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(baseStyles);
            Application.Current!.Styles.Remove(buttonStyles);
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task PluginMarketRendersListBeforeDelayedDiscoverAndPreservesListControls()
    {
        if (OperatingSystem.IsMacOS())
            MacExplorer.Platforms.MacOS.MacFontLifetime.Prepare();

        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-plugins-order-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var pluginStore = new PluginStore(Path.Combine(root.FullName, "plugins"));
        var pluginManager = new PluginManager(Path.Combine(root.FullName, "work"), pluginStore);

        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.23"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(pluginManager)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var componentStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        var buttonStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ButtonStyles.axaml"));
        var baseStyles = (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml"));
        Application.Current!.Styles.Add(componentStyles);
        Application.Current!.Styles.Add(buttonStyles);
        Application.Current!.Styles.Add(baseStyles);

        var listManifest = new PluginManifest
        {
            Id = "com.macexplorer.list-first",
            Name = "先到的列表插件",
            Version = "1.0.0",
            ApiVersion = 3,
            Category = "dev",
            Summary = "列表响应先到，应立即显示。"
        };
        var listItem = new PluginMarketItem(
            Manifest: listManifest,
            DownloadUrl: "https://example.com/list-first.mexplug",
            Size: 1024,
            Sha256: new string('d', 64),
            Category: "dev",
            Summary: listManifest.Summary,
            InstallCount: 1,
            LikeCount: 1);
        var featuredManifest = new PluginManifest
        {
            Id = "com.macexplorer.delayed-discover",
            Name = "稍后到达的精选插件",
            Version = "2.0.0",
            ApiVersion = 3,
            Category = "media",
            Summary = "发现响应较慢，不应阻塞列表。"
        };
        var featuredItem = new PluginMarketItem(
            Manifest: featuredManifest,
            DownloadUrl: "https://example.com/delayed-discover.mexplug",
            Size: 2048,
            Sha256: new string('e', 64),
            Category: "media",
            Summary: featuredManifest.Summary,
            InstallCount: 2,
            LikeCount: 2,
            IsFeatured: true);
        var categories = new[]
        {
            new PluginMarketCategoryCount("all", 2),
            new PluginMarketCategoryCount("dev", 1),
            new PluginMarketCategoryCount("media", 1)
        };
        var listJson = JsonSerializer.Serialize(
            new PluginMarketPage([listItem], false, 1, categories),
            PluginMarketJsonContext.Default.PluginMarketPage);
        var discoverJson = JsonSerializer.Serialize(
            new PluginMarketDiscoverResponse("2026-12-17", featuredItem, [featuredItem], [featuredItem], categories, 2),
            PluginMarketJsonContext.Default.PluginMarketDiscoverResponse);
        var discoverGate = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new AsyncStubHttpHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/List", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(listJson, System.Text.Encoding.UTF8, "application/json")
                });
            }
            if (path.EndsWith("/Discover", StringComparison.Ordinal))
            {
                return discoverGate.Task;
            }
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        var market = new PluginMarketClient(http, "http://127.0.0.1/api/PluginMarket/");
        var settingsView = new SettingsView();
        settingsView.ConfigurePluginMarketForTest(pluginManager, market);
        var window = new AppWindow
        {
            Width = 1100,
            Height = 820,
            RequestedThemeVariant = ThemeVariant.Light,
            Content = settingsView
        };

        try
        {
            window.Show();
            settingsView.SelectPage("plugins");

            var listName = await WaitForPluginMarketTextAsync(settingsView, window, "先到的列表插件");
            var searchBox = window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input"));
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == "本周精选");

            discoverGate.TrySetResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(discoverJson, System.Text.Encoding.UTF8, "application/json")
            });
            await WaitForPluginMarketTextAsync(settingsView, window, "稍后到达的精选插件");

            Assert.Contains(listName, window.GetVisualDescendants().OfType<TextBlock>());
            Assert.Same(searchBox, window.GetVisualDescendants().OfType<TextBox>().Single(t => t.Classes.Contains("plugin-search-input")));
        }
        finally
        {
            discoverGate.TrySetCanceled();
            window.Close();
            settingsView.Dispose();
            Application.Current!.Styles.Remove(baseStyles);
            Application.Current!.Styles.Remove(buttonStyles);
            Application.Current!.Styles.Remove(componentStyles);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    private static async Task<TextBlock> WaitForPluginMarketTextAsync(SettingsView settingsView, Window window, string text)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            var match = window.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault(t => t.Text == text);
            if (match != null) return match;
            await Task.Delay(20);
        }

        throw new TimeoutException($"插件市场未显示文本：{text}");
    }

    private static Border FindPluginCard(Control root, string pluginName)
        => root.GetVisualDescendants()
            .OfType<Border>()
            .First(border => border.Classes.Contains("settings-group") &&
                             border.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == pluginName));

    private static async Task<T> WaitForVisualAsync<T>(Visual root, Func<T, bool> predicate, string description)
        where T : Visual
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            var match = root.GetVisualDescendants().OfType<T>().FirstOrDefault(predicate);
            if (match != null) return match;
            await Task.Delay(20);
        }

        throw new TimeoutException($"设置页未显示：{description}");
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, string description)
    {
        for (int attempt = 0; attempt < 100; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(20);
        }

        throw new TimeoutException($"设置页状态未完成：{description}");
    }

    [AvaloniaFact]
    public async Task CheckUpdateWithNewVersionAndFirstToastPreserveAboutTabSelection()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-update-tab-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var updateService = new StubUpdateService("2.0.30", new VersionInfo { Version = "2.0.31", Memo = "新版本日志" });
        var monitor = new AppUpdateMonitor(ct => updateService.CheckVersionAsync(ct));
        var discovered = new List<string>();
        monitor.NewUpdateDiscovered += v => discovered.Add(v.Version);
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(updateService)
            .AddSingleton(monitor)
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        using var fileList = CreateViewModel(new FakeFileService(root.FullName));
        using var tab = new ExplorerTabViewModel(fileList);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var window = new Window { Width = 1100, Height = 720, Content = workspace };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();

            await fileList.NavigateToAsync(VirtualPath.Settings);
            Dispatcher.UIThread.RunJobs();

            fileList.RequestSettingsTarget("about");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var settingsView = Assert.IsType<SettingsView>(workspace.FindControl<ContentControl>("SettingsViewHost")!.Content);
            var settingsTabs = settingsView.FindControl<TabControl>("SettingsTabs")!;
            Assert.Equal("about", Assert.IsType<LazyTabItem>(settingsTabs.SelectedItem).PageKey);

            // Manual check finding a newer version updates the monitor without firing a redundant discovery toast or resetting the page.
            var updateButton = settingsView.FindControl<Button>("UpdateButton")!;
            updateButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal("2.0.31", monitor.AvailableUpdate?.Version);
            Assert.Empty(discovered);
            Assert.Equal("about", Assert.IsType<LazyTabItem>(settingsTabs.SelectedItem).PageKey);

            // Showing the first toast on this window attaches ToastStyles to the notification manager without resetting SettingsTabs.
            AppToast.For(window).Show(new Avalonia.Controls.Notifications.Notification(
                "提示", "内容", Avalonia.Controls.Notifications.NotificationType.Information));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            Assert.Equal("about", Assert.IsType<LazyTabItem>(settingsTabs.SelectedItem).PageKey);
            Assert.Empty(window.Styles.OfType<MacExplorer.Assets.ToastStyles>());

            // Even if another style collection is added to the host window later, SettingsTabs keeps its selected page.
            var extraStyles = new Styles();
            window.Styles.Add(extraStyles);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Equal("about", Assert.IsType<LazyTabItem>(settingsTabs.SelectedItem).PageKey);
        }
        finally
        {
            window.Close();
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    [AvaloniaFact]
    public void AllSettingsPagesAndSharedContainersDoNotClipExteriorShadows()
    {
        var settings = new InMemorySettingsService();
        var root = Directory.CreateTempSubdirectory("fk-settings-shadows-");
        var previousServices = App.Services;
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var provider = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IDefaultAppService>(new AppUpdateTests.DefaultAppServiceStub())
            .AddSingleton<IThemeService>(new AppUpdateTests.ThemeServiceStub())
            .AddSingleton<ITypographyService>(new AppUpdateTests.TypographyServiceStub())
            .AddSingleton<IOpenWithAppService>(new AppUpdateTests.OpenWithAppServiceStub())
            .AddSingleton<IAppUpdateService>(new StubUpdateService("2.0.38"))
            .AddSingleton<IInteractionStyleService>(new InteractionStyleService(settings))
            .AddSingleton<IGlobalSearchScopeService>(new GlobalSearchScopeService(settings))
            .AddSingleton<ILocalSendService>(_ => null!)
            .AddSingleton<ILocalizationService>(language)
            .AddSingleton<IPinnedFolderService>(_ => null!)
            .AddSingleton<MacExplorer.Copilot.CopilotSettings>()
            .AddSingleton<MacExplorer.Copilot.CopilotCredentialStore>()
            .AddSingleton<MacExplorer.Copilot.CopilotSkillCatalog>()
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = provider;

        using var theme = new FastListTestTheme();
        var styles = new[]
        {
            (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")),
            (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")),
            (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ButtonStyles.axaml")),
            (Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/CopilotStyles.axaml"))
        };
        foreach (var style in styles) Application.Current!.Styles.Add(style);

        var settingsView = new SettingsView();
        var window = new AppWindow { Width = 1280, Height = 800, RequestedThemeVariant = ThemeVariant.Dark, Content = settingsView };
        var clips = new List<string>();
        try
        {
            window.Show();
            string[] pages = ["general", "appearance", "display", "sidebar", "files", "search", "openwith", "integrations", "plugins", "copilot", "shortcuts", "about"];
            foreach (var page in pages)
            {
                settingsView.SelectPage(page);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                if (page == "shortcuts")
                    Assert.False(settingsView.FindControl<ContentControl>("ShortcutSettingsHost")!.ClipToBounds);
                if (page == "appearance")
                    Assert.False(settingsView.GetVisualDescendants().OfType<BackgroundThemeSettingsView>().Single().ClipToBounds);
                CollectShadowClips(window, $"Settings:{page}", clips);
            }

            var diskView = new DiskManagementView();
            var diskWindow = new AppWindow { Width = 960, Height = 720, RequestedThemeVariant = ThemeVariant.Dark, Content = diskView };
            try
            {
                diskWindow.Show();
                diskView.FindControl<ScrollViewer>("DiskDetailsScroll")!.IsVisible = true;
                var expander = diskView.FindControl<Expander>("TechnicalDetails")!;
                expander.IsExpanded = true;
                Dispatcher.UIThread.RunJobs();
                diskWindow.UpdateLayout();
                Assert.False(expander.ClipToBounds);
                CollectShadowClips(diskWindow, "DiskManagementView", clips);
            }
            finally { diskWindow.Close(); }

            var copilotView = new CopilotPanelView();
            Assert.True(copilotView.FindControl<StackPanel>("CopilotTranscript")!.Margin.Left >= 8);
            Assert.True(copilotView.FindControl<StackPanel>("CopilotTranscript")!.Margin.Top >= 8);

            Assert.Empty(clips);
        }
        finally
        {
            window.Close();
            settingsView.Dispose();
            foreach (var style in styles.Reverse()) Application.Current!.Styles.Remove(style);
            App.Services = previousServices;
            root.Delete(true);
        }
    }

    private static void CollectShadowClips(Visual root, string scope, List<string> clips)
    {
        foreach (var visual in root.GetVisualDescendants())
        {
            if (!visual.IsEffectivelyVisible || visual.Bounds.Width <= 0 || visual.Bounds.Height <= 0) continue;
            var shadows = visual is Border border ? border.BoxShadow : default;
            if (shadows.Count == 0) continue;
            double l = 0, t = 0, r = 0, b = 0;
            foreach (var s in shadows)
            {
                if (s.IsInset || s.Color.A == 0 || (s.Blur <= 0 && s.Spread <= 0 && s.OffsetX == 0 && s.OffsetY == 0)) continue;
                var reach = Math.Max(0, s.Blur + s.Spread);
                l = Math.Max(l, Math.Max(0, reach - s.OffsetX));
                r = Math.Max(r, Math.Max(0, reach + s.OffsetX));
                t = Math.Max(t, Math.Max(0, reach - s.OffsetY));
                b = Math.Max(b, Math.Max(0, reach + s.OffsetY));
            }
            if (l == 0 && t == 0 && r == 0 && b == 0) continue;

            var shadowRect = new Rect(-l, -t, visual.Bounds.Width + l + r, visual.Bounds.Height + t + b);
            for (var ancestor = visual.GetVisualParent(); ancestor != null; ancestor = ancestor.GetVisualParent())
            {
                var isScroller = ancestor is Avalonia.Controls.Presenters.ScrollContentPresenter or ScrollViewer;
                if (ancestor.ClipToBounds)
                {
                    var p1 = visual.TranslatePoint(shadowRect.TopLeft, ancestor);
                    var p2 = visual.TranslatePoint(shadowRect.BottomRight, ancestor);
                    if (p1.HasValue && p2.HasValue)
                    {
                        var cl = Math.Max(0, -p1.Value.X);
                        var ct = Math.Max(0, -p1.Value.Y);
                        var cr = Math.Max(0, p2.Value.X - ancestor.Bounds.Width);
                        var cb = Math.Max(0, p2.Value.Y - ancestor.Bounds.Height);
                        var clipped = (cl > 0.5 && (!isScroller || cl <= l + 2))
                            || (cr > 0.5 && (!isScroller || cr <= r + 2))
                            || (ct > 0.5 && (!isScroller || ct <= t + 2))
                            || (cb > 0.5 && (!isScroller || cb <= b + 2));
                        if (clipped)
                            clips.Add($"{scope}: {visual.GetType().Name}#{visual.Name} clipped by {ancestor.GetType().Name}#{ancestor.Name} (L={cl:F1},T={ct:F1},R={cr:F1},B={cb:F1})");
                    }
                }
                if (isScroller) break;
            }
        }
    }

    private static double TopY(Control control, Visual root)
    {
        var point = control.TranslatePoint(new Point(0, 0), root);
        Assert.True(point.HasValue);
        return point!.Value.Y;
    }

    private static double CenterY(Control control, Visual root)
    {
        var point = control.TranslatePoint(new Point(0, control.Bounds.Height / 2), root);
        Assert.True(point.HasValue);
        return point!.Value.Y;
    }

    private sealed class TwoItemOpenWithStub : IOpenWithAppService
    {
        private readonly List<OpenWithApp> _apps =
        [
            new OpenWithApp { Id = 1, Label = "Finder", BundleId = BuiltInOpenWithActions.RevealInFinderBundleId, IsTopLevel = false },
            new OpenWithApp { Id = 2, Label = "VS Code", BundleId = "com.microsoft.VSCode", IsTopLevel = true }
        ];
        public Task<List<OpenWithApp>> GetAllAsync() => Task.FromResult(_apps.ToList());
        public Task<List<OpenWithApp>> GetTopLevelAppsAsync() => Task.FromResult(_apps.Where(a => a.IsTopLevel).ToList());
        public Task<List<OpenWithApp>> GetSubmenuAppsAsync() => Task.FromResult(_apps.Where(a => !a.IsTopLevel).ToList());
        public Task<string?> GetAppIconBase64Async(string bundleId) => Task.FromResult<string?>(null);
        public Task<string?> GetAppIconBase64ByPathAsync(string appPath) => Task.FromResult<string?>(null);
        public Task AddAsync(string bundleId, string label, bool isTopLevel, string? iconBase64 = null) => Task.CompletedTask;
        public Task UpdateAsync(int id, string? label, bool? isTopLevel, int? sortOrder) => Task.CompletedTask;
        public Task RemoveAsync(int id) => Task.CompletedTask;
        public Task<int> RemoveUnavailableAppsAsync() => Task.FromResult(0);
        public Task<List<AppListItem>> GetInstalledAppsAsync() => Task.FromResult(new List<AppListItem>());
    }

    [AvaloniaFact]
    public void SearchPageShowsStartupIndexingToggleOffByDefaultWithCustomAndDefaultScopes()
    {
        var settings = new InMemorySettingsService();
        using var theme = new FastListTestTheme();
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var dialog = new SettingsDialog(
            new AppUpdateTests.DefaultAppServiceStub(),
            settings,
            new AppUpdateTests.ThemeServiceStub(),
            new AppUpdateTests.TypographyServiceStub(),
            new AppUpdateTests.OpenWithAppServiceStub(),
            new StubUpdateService("2.0.40"),
            localizationService: language)
        {
            Width = 900,
            Height = 680
        };

        try
        {
            dialog.Show();
            var tabs = dialog.FindControl<TabControl>("SettingsTabs")!;
            tabs.SelectedIndex = tabs.Items.OfType<LazyTabItem>().ToList().FindIndex(p => p.PageKey == "search");
            Dispatcher.UIThread.RunJobs();
            dialog.UpdateLayout();

            var toggle = dialog.FindControl<ToggleSwitch>("StartupIndexToggle")!;
            var scopeRow = dialog.FindControl<Border>("StartupIndexScopeRow")!;
            var scopeCombo = dialog.FindControl<ComboBox>("StartupIndexScopeCombo")!;
            Assert.False(toggle.IsChecked);
            Assert.False(scopeRow.IsVisible);
            Assert.Equal(2, scopeCombo.Items.Count);

            toggle.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            Assert.True(settings.Get(Services.Search.SearchIndexSettings.EnabledKey, false));
            Assert.True(scopeRow.IsVisible);
            Assert.Equal(0, scopeCombo.SelectedIndex);

            var tags = scopeCombo.Items.OfType<ComboBoxItem>().Select(i => i.Tag?.ToString() ?? string.Empty).ToArray();
            Assert.Equal(["custom", "default"], tags);

            scopeCombo.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Services.Search.StartupIndexScope.Default, Services.Search.SearchIndexSettings.GetScope(settings));
        }
        finally
        {
            dialog.Close();
        }
    }

    private static double RightEdgeX(Control control, Visual root)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width, 0), root);
        Assert.True(point.HasValue, $"Failed to project right edge for {control.Name}");
        return point!.Value.X;
    }

    private sealed class RecordingLauncher : ILauncher
    {
        public List<Uri> LaunchedUris { get; } = [];
        public Task<bool> LaunchUriAsync(Uri uri) { LaunchedUris.Add(uri); return Task.FromResult(true); }
        public Task<bool> LaunchFileAsync(IStorageItem storageItem) => Task.FromResult(true);
    }

    private sealed class StubUpdateService(string version, VersionInfo? latest = null) : IAppUpdateService
    {
        public string CurrentVersion => version;
        public Uri? UpdatePageUri => null;
        public Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default) => Task.FromResult(latest);
        public Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default) => Task.FromResult(latest);
        public Task DownloadAndInstallAsync(VersionInfo versionInfo, IProgress<(double Progress, string Status)>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AsyncStubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await responder(request).WaitAsync(cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }
}
