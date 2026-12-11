#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Tools.Testing;

/// <summary>Opt-in rendering/lifetime checks using synthetic tasks in an isolated native app.</summary>
internal static class TaskProgressRingSmoke
{
    public static async Task RunAsync(MainWindow owner)
    {
        var root = RuntimePaths.TestRoot ?? throw new InvalidOperationException("An isolated test profile is required.");
        var output = Path.Combine(root, "task-progress-ring");
        Directory.CreateDirectory(output);
        var checks = new List<object>();
        string? error = null;
        AppWindow? probe = null;
        try
        {
            var manager = App.Services.GetRequiredService<IBackgroundTaskManager>();
            var task = manager.AddTask("Progress bar rendering fixture", BackgroundTaskKind.Copy);
            var bar = owner.StatusTaskProgressBar!;
            var button = owner.StatusTaskButton!;
            await WaitAsync(() => button.IsVisible && bar.IsAnimationActive);
            foreach (var dark in new[] { false, true })
            {
                owner.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
                foreach (var value in new[] { 0d, 25, 50, 100 })
                {
                    manager.UpdateProgress(task.Id, value, "");
                    await WaitAsync(() => bar.Value == value);
                    await Task.Delay(180);
                    await CaptureAsync(bar, $"{(dark ? "dark" : "light")}-{value:0}", 4);
                }
                manager.UpdateProgress(task.Id, 50, "");
                await WaitAsync(() => bar.Value == 50);
                await Task.Delay(180);
                owner.MinWidth = 0; owner.Width = 720;
                await CaptureAsync(owner, dark ? "window-dark" : "window-light", 1);
            }
            manager.UpdateProgress(task.Id, 62, "");
            await WaitAsync(() => bar.Value == 62);
            await Task.Delay(180);
            await CaptureAsync(bar, "flow-a", 4);
            var before = bar.AnimationFrameCount;
            await WaitAsync(() => bar.AnimationFrameCount >= before + 20);
            await CaptureAsync(bar, "flow-b", 4);
            checks.Add(new { scenario = "running", frames = bar.AnimationFrameCount - before });

            task.State = BackgroundTaskState.Paused;
            manager.UpdateProgress(task.Id, 62, "");
            await WaitAsync(() => !bar.IsAnimating);
            await AssertStoppedAsync(bar, "paused");
            await CaptureAsync(bar, "paused", 4);
            task.State = BackgroundTaskState.Running; task.IsIndeterminate = true;
            manager.UpdateProgress(task.Id, 62, "");
            await WaitAsync(() => bar.IsIndeterminate && bar.IsAnimating);
            await CaptureAsync(bar, "indeterminate", 4);
            if (ToolTip.GetTip(button)!.ToString()!.Contains('%')) throw new InvalidOperationException("Unknown progress reported a percentage.");

            button.IsVisible = false;
            await AssertStoppedAsync(bar, "ancestor-hidden");
            button.IsVisible = true;
            before = bar.AnimationFrameCount;
            await WaitAsync(() => bar.AnimationFrameCount > before);
            owner.WindowState = WindowState.Minimized;
            await AssertStoppedAsync(bar, "minimized");
            owner.WindowState = WindowState.Normal;
            owner.Show(); owner.Activate();
            before = bar.AnimationFrameCount;
            await WaitAsync(() => bar.AnimationFrameCount > before);
            owner.Hide();
            await AssertStoppedAsync(bar, "window-hidden");
            owner.Show();
            before = bar.AnimationFrameCount;
            await WaitAsync(() => bar.AnimationFrameCount > before);

            task.IsIndeterminate = false;
            manager.UpdateProgress(task.Id, 62, "");
            await WaitAsync(() => !bar.IsIndeterminate && bar.Value == 62);
            await Task.Delay(180);
            manager.CompleteTask(task.Id);
            await WaitAsync(() => !bar.IsAnimating && button.Classes.Contains("completed"));
            await AssertStoppedAsync(bar, "completed");
            await CaptureAsync(button, "completed", 2);

            var testBar = new AnimatedProgressBar { Value = 45, IsAnimating = true };
            var host = new Border { Child = testBar };
            probe = new AppWindow { Width = 240, Height = 160, Content = host };
            probe.Show();
            await WaitAsync(() => testBar.AnimationFrameCount > 2);
            host.Child = null;
            await WaitAsync(() => testBar.RenderResourcesReleased);
            await AssertStoppedAsync(testBar, "detached");
            host.Child = testBar;
            before = testBar.AnimationFrameCount;
            await WaitAsync(() => testBar.AnimationFrameCount > before + 2);
            probe.Close();
            await WaitAsync(() => testBar.RenderResourcesReleased);
            await AssertStoppedAsync(testBar, "closed");
            checks.Add(new { scenario = "render-resources-released", released = testBar.RenderResourcesReleased });
        }
        catch (Exception ex) { error = ex.ToString(); }
        finally
        {
            probe?.Close();
            await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
                JsonSerializer.Serialize(new { success = error == null, checks, error }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"Task progress bar smoke: {output}; success={error == null}");
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(error == null ? 0 : 1);
        }

        async Task AssertStoppedAsync(AnimatedProgressBar bar, string scenario)
        {
            await CommitAsync(bar);
            await Task.Delay(100);
            var before = bar.AnimationFrameCount;
            await Task.Delay(180);
            var frames = bar.AnimationFrameCount - before;
            checks.Add(new { scenario, frames });
            if (frames != 0) throw new InvalidOperationException($"Animation continued while {scenario}: {frames} frames.");
        }

        async Task CaptureAsync(Visual visual, string name, double scale)
        {
            await CommitAsync(visual);
            var composition = (visual is AnimatedProgressBar
                ? ElementComposition.GetElementChildVisual(visual)
                : ElementComposition.GetElementVisual(visual))!;
            using var bitmap = await composition.Compositor.CreateCompositionVisualSnapshot(composition, scale);
            bitmap.Save(Path.Combine(output, name + ".png"));
        }
    }

    private static async Task CommitAsync(Visual visual)
    {
        if (visual is Control control) control.UpdateLayout();
        if (ElementComposition.GetElementVisual(visual) is { } composition)
            await composition.Compositor.RequestCommitAsync();
    }

    private static async Task WaitAsync(Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(8)) throw new TimeoutException("Progress ring did not reach its expected state.");
            await Task.Delay(20);
        }
    }
}
#endif
