using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "FileTasks")]
public sealed class TaskProgressRingTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    [Trait("Smoke", "UI")]
    public void RingStopsForHiddenAncestorsMinimizedWindowAndDetach()
    {
        var bar = new AnimatedProgressBar { Value = 37, IsAnimating = true };
        var host = new Border { Child = bar };
        var window = new Window { Content = host, Width = 160, Height = 80 };
        try
        {
            window.Show(); window.UpdateLayout();
            Assert.True(bar.IsAnimationActive);
            host.IsVisible = false;
            Assert.False(bar.IsAnimationActive);
            host.IsVisible = true;
            Assert.True(bar.IsAnimationActive);
            window.WindowState = WindowState.Minimized;
            Assert.False(bar.IsAnimationActive);
            window.WindowState = WindowState.Normal;
            Assert.True(bar.IsAnimationActive);
            bar.IsAnimating = false;
            Assert.False(bar.IsAnimationActive);
            bar.IsAnimating = true;
            host.Child = null;
            Assert.False(bar.IsAnimationActive);
            host.Child = bar; window.UpdateLayout();
            Assert.True(bar.IsAnimationActive);
            window.Hide(); Assert.False(bar.IsAnimationActive);
            window.Show(); Assert.True(bar.IsAnimationActive);
            window.Close(); Assert.False(bar.IsAnimationActive);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false, "zh-CN", "未结束任务：2", "总体进度 50%", "任务完成")]
    [InlineData(true, "zh-Hant", "未結束任務：2", "整體進度 50%", "任務完成")]
    [InlineData(false, "en", "Unfinished tasks: 2", "Overall progress 50%", "Tasks completed")]
    [InlineData(true, "fr", "Tâches en cours : 2", "Progression globale 50%", "Tâches terminées")]
    public async Task ButtonUsesAggregateProgressAndRefreshesLanguageWithoutTaskUpdates(
        bool dark, string language, string count, string progress, string completedText)
    {
        using var theme = new FastListTestTheme();
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage("en");
        var manager = new BackgroundTaskManager();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
            configureServices: services => services.AddSingleton<IBackgroundTaskManager>(manager)
                .AddSingleton<ILocalizationService>(localization));
        var window = fixture.Window;
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        window.MinWidth = 0; window.Width = 620;
        // Top-right titlebar task button has been removed in favor of the bottom status bar.
        Assert.Null(window.FindControl<Button>("TaskButton"));
        var button = window.StatusTaskButton!;
        var bar = window.StatusTaskProgressBar!;
        var completedIcon = button.FindControl<PathIcon>("TaskCompletedIcon")!;
        var statusLabel = button.FindControl<TextBlock>("TaskStatusLabel")!;
        window.EnsureTaskOverlayForTesting();
        var panel = window.FindControl<Border>("TaskOverlayPanel")!;
        Assert.False(button.IsVisible);
        var first = manager.AddTask("Copy", BackgroundTaskKind.Copy);
        var second = manager.AddTask("Download", BackgroundTaskKind.RemoteDownload);
        manager.UpdateProgress(first.Id, 20, ""); manager.UpdateProgress(second.Id, 80, "");
        await PumpUntilAsync(() => bar.Value == 50);
        localization.SetLanguage(language);
        await PumpUntilAsync(() => ToolTip.GetTip(button)?.ToString()?.Contains(count) == true);
        Assert.Contains(progress, ToolTip.GetTip(button)!.ToString());
        Assert.Equal(ToolTip.GetTip(button), AutomationProperties.GetName(button));
        window.UpdateLayout();
        Assert.Equal(72, bar.Bounds.Width); Assert.Equal(5, bar.Bounds.Height);
        Assert.True(bar.IsVisible);
        Assert.False(completedIcon.IsVisible);
        Assert.Equal("50%", statusLabel.Text);
        Assert.True(bar.IsAnimating);
        Assert.False(panel.IsVisible);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(panel.IsVisible);

        first.IsIndeterminate = true; manager.UpdateProgress(first.Id, 20, "");
        await PumpUntilAsync(() => bar.IsIndeterminate);
        Assert.DoesNotContain("%", ToolTip.GetTip(button)!.ToString());
        Assert.False(statusLabel.IsVisible);
        first.IsIndeterminate = false;
        first.State = second.State = BackgroundTaskState.Paused;
        manager.UpdateProgress(first.Id, 20, "");
        await PumpUntilAsync(() => !bar.IsAnimating);
        Assert.Contains("muted", bar.Classes);
        manager.CompleteTask(first.Id); manager.CompleteTask(second.Id);
        await PumpUntilAsync(() => button.Classes.Contains("completed"));
        Assert.Equal(100, bar.Value); Assert.False(bar.IsIndeterminate);
        Assert.False(bar.IsVisible);
        Assert.True(completedIcon.IsVisible);
        Assert.True(statusLabel.IsVisible);
        Assert.Equal(completedText, statusLabel.Text);
        Assert.True(panel.IsVisible);
        await PumpUntilAsync(() => !(bool)typeof(Views.MainWindow)
            .GetField("_isTaskPanelAnimating", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PumpUntilAsync(() => !panel.IsVisible);
        // Clicking the completed button re-opens the task panel.
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PumpUntilAsync(() => panel.IsVisible && !(bool)typeof(Views.MainWindow)
            .GetField("_isTaskPanelAnimating", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await PumpUntilAsync(() => !panel.IsVisible);
        var next = manager.AddTask("Another copy", BackgroundTaskKind.Copy);
        manager.UpdateProgress(next.Id, 37, "");
        await PumpUntilAsync(() => bar.Value == 37 && bar.IsAnimating && bar.IsVisible);
        Assert.False(panel.IsVisible);
        manager.CompleteTask(next.Id);
        await PumpUntilAsync(() => !bar.IsAnimating && button.Classes.Contains("completed"));
        Assert.False(panel.IsVisible);
        manager.RemoveTask(first.Id); manager.RemoveTask(second.Id); manager.RemoveTask(next.Id);
        await PumpUntilAsync(() => !button.IsVisible);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task StatusBarKeepsTextLeftButtonsRightAndStaysAccessibleOnHomeWithTasks()
    {
        using var theme = new FastListTestTheme();
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage("zh-CN");
        var manager = new BackgroundTaskManager();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 4,
            configureServices: services => services.AddSingleton<IBackgroundTaskManager>(manager)
                .AddSingleton<ILocalizationService>(localization));
        var window = fixture.Window;
        window.Width = 900;
        var workspace = window.GetVisualDescendants().OfType<Views.ExplorerWorkspaceView>().Single(w => w.IsVisible);
        var tab = workspace.Tab!;
        typeof(ViewModels.FileListViewModel).GetProperty(nameof(ViewModels.FileListViewModel.LocationStatusText))!
            .SetValue(tab.FileList, "可用 120 GB");
        tab.FileList.StatusText = "已复制 1 项";
        var task = manager.AddTask("Copy", BackgroundTaskKind.Copy);
        manager.UpdateProgress(task.Id, 42, "");
        var taskButton = window.StatusTaskButton!;
        await PumpUntilAsync(() => taskButton.IsVisible);
        window.UpdateLayout();

        var summary = workspace.FindControl<TextBlock>("StatusSummaryTextBlock")!;
        var location = workspace.FindControl<Border>("LocationStatusHost")!;
        var actions = workspace.FindControl<StackPanel>("StatusBarActionsPanel")!;
        var summaryX = summary.TranslatePoint(default, window)!.Value.X;
        var locationX = location.TranslatePoint(default, window)!.Value.X;
        var actionsX = actions.TranslatePoint(default, window)!.Value.X;
        Assert.True(summaryX < locationX, $"Expected summary ({summaryX}) left of location ({locationX}).");
        Assert.True(locationX + location.Bounds.Width <= actionsX, $"Expected location text left of right action buttons ({actionsX}).");

        var statusBar = workspace.FindControl<Border>("StatusBar")!;
        var rootLayout = window.FindControl<Border>("RootLayout")!;
        var sidebarMaterialHost = workspace.FindControl<Grid>("SidebarMaterialHost")!;
        var paneLayoutHost = window.FindControl<Grid>("PaneLayoutHost")!;
        var rootBottom = rootLayout.TranslatePoint(new Point(0, rootLayout.Bounds.Height), window)!.Value.Y;
        var statusTop = statusBar.TranslatePoint(default, window)!.Value.Y;
        var statusBottom = statusBar.TranslatePoint(new Point(0, statusBar.Bounds.Height), window)!.Value.Y;
        Assert.Equal(rootBottom, statusBottom, 1);

        var visualMidY = (statusTop + statusBar.BorderThickness.Top + rootBottom) / 2.0;
        var summaryMidY = summary.TranslatePoint(new Point(0, summary.Bounds.Height / 2.0), window)!.Value.Y;
        var taskButtonMidY = taskButton.TranslatePoint(new Point(0, taskButton.Bounds.Height / 2.0), window)!.Value.Y;
        Assert.InRange(Math.Abs(summaryMidY - visualMidY), 0, 1);
        Assert.InRange(Math.Abs(taskButtonMidY - visualMidY), 0, 1);
        var sidebarBottom = sidebarMaterialHost.TranslatePoint(new Point(0, sidebarMaterialHost.Bounds.Height), window)!.Value.Y;
        Assert.Equal(12, rootBottom - sidebarBottom, 1);
        Assert.Equal(new Thickness(8, 8, 8, 0), paneLayoutHost.Margin);

        // Split mode restores the 8px bottom window inset for pane shadows.
        fixture.AddTab();
        fixture.Model.SetPaneLayout(ViewModels.PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.Equal(new Thickness(8), paneLayoutHost.Margin);
        Assert.Equal(4, sidebarMaterialHost.Margin.Bottom);

        fixture.Model.SetPaneLayout(ViewModels.PaneLayout.Single);
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert.Equal(new Thickness(8, 8, 8, 0), paneLayoutHost.Margin);

        // Switch to Home page: status bar stays visible for active tasks with file text hidden.
        tab.FileList.GoHome();
        Dispatcher.UIThread.RunJobs();
        Assert.True(statusBar.IsVisible);
        Assert.False(summary.IsVisible);
        Assert.True(taskButton.IsVisible);

        // Removing the task hides the Home page status bar again.
        manager.CompleteTask(task.Id);
        await PumpUntilAsync(() => taskButton.Classes.Contains("completed"));
        Assert.True(statusBar.IsVisible);
        manager.RemoveTask(task.Id);
        await PumpUntilAsync(() => !taskButton.IsVisible);
        Assert.False(statusBar.IsVisible);
    }

    [AvaloniaFact]
    [Trait("Smoke", "UI")]
    public async Task FailedTaskKeepsGhostHoverAndPlacesTooltipAboveStatusBar()
    {
        using var theme = new FastListTestTheme();
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage("zh-CN");
        var manager = new BackgroundTaskManager();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
            configureServices: services => services.AddSingleton<IBackgroundTaskManager>(manager)
                .AddSingleton<ILocalizationService>(localization));
        var window = fixture.Window;
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var button = window.StatusTaskButton!;
        var bar = window.StatusTaskProgressBar!;
        var statusLabel = button.FindControl<TextBlock>("TaskStatusLabel")!;

        var task = manager.AddTask("Copy", BackgroundTaskKind.Copy);
        manager.FailTask(task.Id, "Disk full");
        await PumpUntilAsync(() => bar.Classes.Contains("failed"));

        Assert.DoesNotContain("danger", button.Classes);
        Assert.Contains("status-task-button", button.Classes);
        Assert.Contains("failed", bar.Classes);
        Assert.Contains("danger", statusLabel.Classes);
        Assert.Equal(PlacementMode.TopEdgeAlignedRight, ToolTip.GetPlacement(button));
        Assert.True(ToolTip.GetVerticalOffset(button) < 0);
    }

    [AvaloniaFact]
    [Trait("Smoke", "UI")]
    public async Task SplitViewShowsExtractionProgressInOriginatingPaneAndAnchorsOverlayThere()
    {
        using var theme = new FastListTestTheme();
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage("zh-CN");
        var manager = new BackgroundTaskManager();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
            configureServices: services => services.AddSingleton<IBackgroundTaskManager>(manager)
                .AddSingleton<ILocalizationService>(localization));
        var window = fixture.Window;
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        window.Width = 1200;
        window.Height = 760;

        var leftTab = fixture.Model.SelectedTab!;
        var rightTab = fixture.AddTab();
        fixture.Model.SetPaneLayout(ViewModels.PaneLayout.TwoColumns);
        fixture.Model.SelectedTab = leftTab;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();

        var workspaces = window.GetVisualDescendants().OfType<Views.ExplorerWorkspaceView>()
            .Where(w => w.IsVisible)
            .OrderBy(Grid.GetColumn)
            .ToArray();
        Assert.Equal(2, workspaces.Length);
        var leftWorkspace = workspaces[0];
        var rightWorkspace = workspaces[1];
        Assert.Same(leftTab, leftWorkspace.Tab);
        Assert.Same(rightTab, rightWorkspace.Tab);

        BackgroundTaskInfo leftTask;
        using (FileTaskOrigin.Enter(leftTab.FileList.TaskOriginId))
            leftTask = manager.AddTask("正在解压...", BackgroundTaskKind.Extract);
        manager.UpdateProgress(leftTask.Id, 44, "console.tar.gz");

        await PumpUntilAsync(() => leftWorkspace.StatusTaskButton.IsVisible && leftWorkspace.StatusTaskProgressBar.Value == 44);
        Assert.False(rightWorkspace.StatusTaskButton.IsVisible);

        // Switching focus to the right pane keeps the left extraction progress in the left pane.
        fixture.Model.SelectedTab = rightTab;
        Dispatcher.UIThread.RunJobs();
        Assert.True(leftWorkspace.StatusTaskButton.IsVisible);
        Assert.False(rightWorkspace.StatusTaskButton.IsVisible);

        // Clicking the left pane's task button opens the overlay anchored toward the left pane.
        leftWorkspace.StatusTaskButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.EnsureTaskOverlayForTesting();
        var panel = window.FindControl<Border>("TaskOverlayPanel")!;
        await PumpUntilAsync(() => panel.IsVisible);
        Assert.True(panel.Margin.Right > 100, $"Expected overlay anchored over left pane, got Right margin {panel.Margin.Right}.");

        // Starting another task in the right pane shows its progress independently in the right pane.
        BackgroundTaskInfo rightTask;
        using (FileTaskOrigin.Enter(rightTab.FileList.TaskOriginId))
            rightTask = manager.AddTask("正在解压...", BackgroundTaskKind.Extract);
        manager.UpdateProgress(rightTask.Id, 75, "other.zip");

        await PumpUntilAsync(() => rightWorkspace.StatusTaskButton.IsVisible && rightWorkspace.StatusTaskProgressBar.Value == 75);
        Assert.Equal(44, leftWorkspace.StatusTaskProgressBar.Value);
        Assert.Equal(75, rightWorkspace.StatusTaskProgressBar.Value);
    }

    private static async Task PumpUntilAsync(Func<bool> done)
    {
        var timer = Stopwatch.StartNew();
        while (!done())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), "Task button did not reach its expected state.");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }
    }
}
