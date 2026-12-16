using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
using MacExplorer.Services;
using MacExplorer.Services.Impl;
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

            Control[] rightControls =
            [
                settingsView.FindControl<Control>("LanguageCombo")!,
                settingsView.FindControl<Control>("DefaultManagerToggle")!,
                settingsView.FindControl<Control>("AiAnalysisToggle")!,
                settingsView.FindControl<Control>("RestoreFolderTabsToggle")!,
                settingsView.FindControl<Control>("PhotoLocationToggle")!,
                settingsView.FindControl<Control>("OptimizeDatabaseButton")!
            ];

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

    private sealed class StubUpdateService(string version) : IAppUpdateService
    {
        public string CurrentVersion => version;
        public Uri? UpdatePageUri => null;
        public Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task DownloadAndInstallAsync(VersionInfo versionInfo, IProgress<(double Progress, string Status)>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
