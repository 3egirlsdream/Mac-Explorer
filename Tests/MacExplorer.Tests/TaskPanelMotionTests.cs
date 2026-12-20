using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "FileTasks")]
public sealed class TaskPanelMotionTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData("zh-CN", "任务")]
    [InlineData("zh-Hant", "任務")]
    [InlineData("en", "Tasks")]
    [InlineData("fr", "Tâches")]
    public void TaskWindowUsesTheGeneralTaskTitle(string language, string expected)
    {
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage(language);
        var window = new TaskPanel();
        try { Assert.Equal(expected, window.Title); }
        finally { window.Close(); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false, 620)]
    [InlineData(true, 620)]
    [InlineData(false, 1100)]
    [InlineData(true, 1100)]
    public async Task PanelDefersHiddenAndAnimatingUpdatesThenShowsTheLatestProgress(bool dark, int width)
    {
        using var theme = new FastListTestTheme();
        using var localization = new LocalizationService(new ShortcutMemorySettings());
        localization.SetLanguage("en");
        var manager = new BackgroundTaskManager();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
            configureServices: services => services.AddSingleton<IBackgroundTaskManager>(manager));
        var window = fixture.Window;
        window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        window.Width = width;
        for (var i = 0; i < 12; i++) manager.CompleteTask(manager.AddTask("Create " + i, BackgroundTaskKind.Create).Id);
        var active = manager.AddTask("Copy", BackgroundTaskKind.Copy);
        for (var i = 0; i < 100; i++) manager.UpdateProgress(active.Id, i % 50, "file.txt");
        await PumpUntilAsync(() => (int)Field("_taskRefreshPending").GetValue(window)! == 0);
        Assert.Null(Field("_fileTaskPresenter").GetValue(window));

        window.EnsureTaskOverlayForTesting();
        var panel = window.FindControl<Border>("TaskOverlayPanel")!;
        Assert.False(panel.IsVisible);
        var opening = Slide(window, true);
        var rows = panel.GetVisualDescendants().OfType<Border>().Where(row => row.Classes.Contains("file-task-row")).ToArray();
        Assert.Equal(13, rows.Length);
        var progress = Assert.Single(panel.GetVisualDescendants().OfType<ProgressBar>().Where(bar => bar.IsVisible));
        var previous = progress.Value;
        manager.UpdateProgress(active.Id, 73, "new-file.txt");
        typeof(MainWindow).GetMethod("RefreshTaskUi", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, null);
        if (!opening.IsCompleted) Assert.Equal(previous, progress.Value);
        await PumpUntilAsync(() => opening.IsCompleted);
        await opening;
        Assert.Equal(73, progress.Value);
        Assert.Equal("Tasks", window.FindControl<TextBlock>("TaskPanelTitle")!.Text);
        Assert.Null(panel.RenderTransform);
        if (ElementComposition.GetElementVisual(panel) is { } visual)
            Assert.Equal(default, visual.Translation);

        var closing = Slide(window, false);
        Assert.False(panel.IsHitTestVisible);
        await PumpUntilAsync(() => closing.IsCompleted);
        await closing;
        Assert.False(panel.IsVisible);
        var reopening = Slide(window, true);
        await PumpUntilAsync(() => reopening.IsCompleted);
        await reopening;
        Assert.True(panel.IsVisible);
        Assert.True(panel.IsHitTestVisible);
        Assert.Equal(1, panel.Opacity);
        Assert.Equal(rows, panel.GetVisualDescendants().OfType<Border>().Where(row => row.Classes.Contains("file-task-row")));
        Assert.All(rows, row => Assert.Contains("compact", row.Classes));
        Assert.True(window.FindControl<Button>("ClearCompletedButton")!.IsVisible);
        Assert.InRange(panel.Width, 280, Math.Min(360, width - 32));
        Assert.Equal(Avalonia.Layout.HorizontalAlignment.Right, panel.HorizontalAlignment);
        Assert.Equal(Avalonia.Layout.VerticalAlignment.Bottom, panel.VerticalAlignment);

        // Mid-flight reversal settles cleanly without getting stuck.
        var closingAgain = Slide(window, false);
        var reopenMidFlight = Slide(window, true);
        await PumpUntilAsync(() => closingAgain.IsCompleted && reopenMidFlight.IsCompleted);
        await closingAgain;
        await reopenMidFlight;
        Assert.True(panel.IsVisible);
        Assert.True(panel.IsHitTestVisible);
        Assert.Equal(1, panel.Opacity);
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void CaptureVisualSnapshotUsesLogicalSizeAndScaledDpi(double scale)
    {
        var panel = new Border
        {
            Width = 200,
            Height = 120,
            Child = new Border
            {
                Margin = new Thickness(10),
                Background = Brushes.White,
                CornerRadius = new CornerRadius(12),
                BoxShadow = BoxShadows.Parse("0 6 16 -4 #40000000"),
                Child = new Border
                {
                    Margin = new Thickness(12, 8),
                    Background = Brushes.White,
                    CornerRadius = new CornerRadius(6),
                    BoxShadow = BoxShadows.Parse("0 1 3 #30000000"),
                    Child = new Border
                    {
                        Width = 20,
                        Height = 14,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Background = Brushes.Black
                    }
                }
            }
        };
        var window = new Window { Width = 300, Height = 200, Content = panel };
        window.Show();
        try
        {
            panel.Measure(new Size(200, 120));
            panel.Arrange(new Rect(0, 0, 200, 120));
            using var bitmap = ViewMotion.CaptureVisualSnapshot(panel, panel.Bounds.Size, scale);
            Assert.Equal(new PixelSize((int)Math.Ceiling(200 * scale), (int)Math.Ceiling(120 * scale)), bitmap.PixelSize);
            Assert.Equal(new Vector(96 * scale, 96 * scale), bitmap.Dpi);
            Assert.Equal(new Size(200, 120), bitmap.Size);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void AnimateFromRectPreservesUnscaledVisual()
    {
        var previous = ViewMotion.ForceReducedMotionForTesting;
        ViewMotion.ForceReducedMotionForTesting = false;
        var target = new Border { Width = 600, Height = 700, Background = Brushes.White };
        var window = new Window { Width = 1200, Height = 700, Content = target };
        window.Show();
        try
        {
            var visual = ElementComposition.GetElementVisual(target);
            Assert.NotNull(visual);
            visual!.Scale = new Vector3D(1.5, 0.8, 1);
            ViewMotion.AnimateFromRect(target, new Rect(0, 0, 1200, 700), new Rect(600, 0, 600, 700), 220);
            Assert.Equal(new Vector3D(1, 1, 1), visual.Scale);
            Assert.Equal(1f, visual.Opacity);
        }
        finally
        {
            ViewMotion.ForceReducedMotionForTesting = previous;
            window.Close();
        }
    }

    private static FieldInfo Field(string name) => typeof(MainWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static Task Slide(MainWindow window, bool show) => (Task)typeof(MainWindow)
        .GetMethod("SlideTaskPanelAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [show])!;
    private static async Task PumpUntilAsync(Func<bool> completed)
    {
        var clock = Stopwatch.StartNew();
        while (!completed())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), "Task panel operation did not finish.");
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
        }
    }
}

