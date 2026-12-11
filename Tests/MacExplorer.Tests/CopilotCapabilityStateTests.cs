using System.Text.Json;
using System.Net;
using System.Text;
using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Copilot")]
public sealed class CopilotCapabilityStateViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public void SortMenuTracksSelectionsAndPriorityDoesNotChangeSortDirection()
    {
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        Avalonia.Application.Current!.Styles.Insert(0, theme);
        var previousServices = App.Services;
        var registry = new AppCapabilityRegistry(null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        using var services = new ServiceCollection()
            .AddSingleton<IAppCapabilityRegistry>(registry).BuildServiceProvider();
        App.Services = services;
        using var pane = CreateViewModel(new FakeFileService("/tmp/FKFinderSortMenu"),
            sortFilter: new SortFilterViewModel { SortField = SortField.Size, SortAscending = false });
        var toolbar = new FinderToolbar { DataContext = pane };
        toolbar.Styles.Add((Avalonia.Styling.Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        toolbar.Styles.Add((Avalonia.Styling.Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var window = new Window { Width = 600, Height = 650, Content = toolbar };
        try
        {
            window.Show();
            var popup = toolbar.FindControl<Avalonia.Controls.Primitives.Popup>("SortDropdown")!;
            var buttons = popup.Child!.GetLogicalDescendants().OfType<Button>().ToArray();
            Assert.Equal(SortPriority.Files, pane.SortPriority);
            toolbar.ToggleMenu(ToolbarMenuKind.Sort);
            Dispatcher.UIThread.RunJobs();
            Assert.True(popup.IsOpen);
            foreach (var priority in Enum.GetValues<SortPriority>())
            {
                var button = Assert.Single(buttons, b => b.Classes.Contains("sort-priority")
                    && b.Tag as string == priority.ToString());
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.True(popup.IsOpen);
                Assert.Equal(priority, pane.SortPriority);
                Assert.Equal(SortField.Size, pane.SortField);
                Assert.False(pane.SortAscending);
                foreach (var (section, selected) in new[] { ("sort-field", "Size"), ("sort-group", "None") })
                {
                    var items = buttons.Where(b => b.Classes.Contains(section)).ToArray();
                    Assert.Equal(selected, Assert.Single(items, b => b.Classes.Contains("selected")).Tag);
                    foreach (var item in items)
                    {
                        var icon = Assert.Single(item.GetLogicalDescendants().OfType<PathIcon>());
                        Assert.Equal(item.Classes.Contains("selected") ? 1d : 0d, icon.Opacity);
                    }
                }
                foreach (var (section, selected) in new[] { ("sort-priority", priority.ToString()), ("sort-direction", "Descending") })
                {
                    var items = buttons.Where(b => b.Classes.Contains(section)).ToArray();
                    var active = Assert.Single(items, b => b.Classes.Contains("selected"));
                    Assert.Equal(selected, active.Tag);
                    Assert.Contains("active", active.Classes);
                }
            }

            var ascButton = Assert.Single(buttons, b => b.Classes.Contains("sort-direction") && b.Tag as string == "Ascending");
            ascButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.SortAscending);
            Assert.True(popup.IsOpen);

            var nameButton = Assert.Single(buttons, b => b.Classes.Contains("sort-field") && b.Tag as string == "Name");
            nameButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(SortField.Name, pane.SortField);
            Assert.True(pane.SortAscending);
            Assert.True(popup.IsOpen);

            popup.Child!.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Escape
            });
            Dispatcher.UIThread.RunJobs();
            Assert.False(popup.IsOpen);
        }
        finally
        {
            toolbar.CloseDropdowns();
            window.Close();
            App.Services = previousServices;
            Avalonia.Application.Current!.Styles.Remove(theme);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void SortPopoverUsesCompactBalancedLayoutInLightAndDarkThemes()
    {
        var app = Avalonia.Application.Current!;
        var theme = new Avalonia.Themes.Fluent.FluentTheme();
        var tokens = (Avalonia.Styling.Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/ThemeTokens.axaml"));
        var styles = (Avalonia.Styling.Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/Styles.axaml"));
        var components = (Avalonia.Styling.Styles)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml"));
        var typography = (Avalonia.Controls.ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://MacExplorer/Assets/TypographyTokens.axaml"));
        app.Resources.MergedDictionaries.Add(typography);
        app.Styles.Insert(0, theme);
        app.Styles.Add(tokens);
        app.Styles.Add(styles);
        app.Styles.Add(components);

        using var pane = CreateViewModel(new FakeFileService("/tmp/FKFinderSortCompact"),
            sortFilter: new SortFilterViewModel
            {
                SortField = SortField.Modified,
                SortAscending = false,
                SortPriority = SortPriority.None,
                GroupField = GroupField.None
            });
        var toolbar = new FinderToolbar { DataContext = pane };
        var window = new Window { Width = 520, Height = 460, Content = toolbar };
        try
        {
            foreach (var variant in new[] { Avalonia.Styling.ThemeVariant.Light, Avalonia.Styling.ThemeVariant.Dark })
            {
                window.RequestedThemeVariant = variant;
                if (!window.IsVisible) window.Show();
                toolbar.ToggleMenu(ToolbarMenuKind.Sort);
                Dispatcher.UIThread.RunJobs();
                var popup = toolbar.FindControl<Avalonia.Controls.Primitives.Popup>("SortDropdown")!;
                Assert.True(popup.IsOpen);
                var border = Assert.IsType<Border>(popup.Child);
                border.UpdateLayout();
                Assert.InRange(border.Bounds.Width, 320, 360);
                Assert.InRange(border.Bounds.Height, 220, 340);

                var buttons = border.GetLogicalDescendants().OfType<Button>().ToArray();
                var sortFields = buttons.Where(b => b.Classes.Contains("sort-field")).ToArray();
                var groupFields = buttons.Where(b => b.Classes.Contains("sort-group")).ToArray();
                var directions = buttons.Where(b => b.Classes.Contains("sort-direction")).ToArray();
                var priorities = buttons.Where(b => b.Classes.Contains("sort-priority")).ToArray();
                var reset = Assert.Single(buttons, b => b.Classes.Contains("sort-reset-btn"));

                Assert.Equal(4, sortFields.Length);
                Assert.Equal(4, groupFields.Length);
                Assert.Equal(2, directions.Length);
                Assert.Equal(3, priorities.Length);

                // Sort-by and Group-by sit side-by-side in two symmetric columns.
                var leftRightEdge = sortFields[0].TranslatePoint(new Avalonia.Point(sortFields[0].Bounds.Width, 0), border)!.Value.X;
                var rightLeftEdge = groupFields[0].TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.X;
                Assert.True(leftRightEdge < rightLeftEdge, "Sort and group columns should sit side by side without overlap.");
                Assert.InRange(Math.Abs(sortFields[0].Bounds.Width - groupFields[0].Bounds.Width), 0, 2);

                // Direction and priority segments sit on single horizontal rows with equal widths.
                var dirY0 = directions[0].TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.Y;
                var dirY1 = directions[1].TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.Y;
                Assert.InRange(Math.Abs(dirY0 - dirY1), 0, 1);
                Assert.InRange(Math.Abs(directions[0].Bounds.Width - directions[1].Bounds.Width), 0, 2);

                var priY0 = priorities[0].TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.Y;
                var priY2 = priorities[2].TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.Y;
                Assert.InRange(Math.Abs(priY0 - priY2), 0, 1);
                Assert.InRange(Math.Abs(priorities[0].Bounds.Width - priorities[2].Bounds.Width), 0, 2);

                var resetTop = reset.TranslatePoint(new Avalonia.Point(0, 0), border)!.Value.Y;
                Assert.True(resetTop > priY0, "Reset button should appear below the priority bar.");

                toolbar.CloseDropdowns();
                Dispatcher.UIThread.RunJobs();
            }
        }
        finally
        {
            toolbar.CloseDropdowns();
            window.Close();
            app.Styles.Remove(components);
            app.Styles.Remove(styles);
            app.Styles.Remove(tokens);
            app.Styles.Remove(theme);
            app.Resources.MergedDictionaries.Remove(typography);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public void ToolbarViewSwitchUsesRegisteredCapability()
    {
        var previousServices = App.Services;
        var registry = new AppCapabilityRegistry(null!, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        using var services = new ServiceCollection()
            .AddSingleton<IAppCapabilityRegistry>(registry).BuildServiceProvider();
        App.Services = services;
        using var pane = CreateViewModel(new FakeFileService("/tmp/FKFinderCopilotToolbar"),
            sortFilter: new SortFilterViewModel { ViewMode = ViewMode.List });
        var toolbar = new FinderToolbar { DataContext = pane };
        var window = new Window { Width = 900, Height = 120, Content = toolbar };
        try
        {
            window.Show();
            toolbar.FindControl<Button>("GridViewToggle")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(ViewMode.Grid, pane.ViewMode);
        }
        finally
        {
            window.Close();
            App.Services = previousServices;
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task CopilotPlanExpiresWhenSourceChangesOrPaneSwitches()
    {
        var files = new FakeFileService("/tmp/FKFinderCopilotCapabilityState");
        var path = Path.Combine(files.HomeDirectory, "sample.txt");
        var stamp = DateTime.UtcNow;
        files.Seed(new FileSystemEntry
        {
            FullPath = path, Name = "sample.txt", Size = 12, LastModified = stamp
        });
        using var pane = CreateViewModel(files);
        using var otherPane = CreateViewModel(files);
        var registry = new AppCapabilityRegistry(files, null!, null!, null!, null!, null!, null!,
            null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);
        var arguments = JsonSerializer.Serialize(new { path, rating = 3 });

        var switched = await registry.PreviewAsync("file.rating", arguments, pane);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.ExecuteApprovedAsync(switched.Id, otherPane));

        var changed = await registry.PreviewAsync("file.rating", arguments, pane);
        files.Seed(new FileSystemEntry
        {
            FullPath = path, Name = "sample.txt", Size = 13, LastModified = stamp.AddSeconds(1)
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.ExecuteApprovedAsync(changed.Id, pane));
    }

    [AvaloniaFact(Explicit = true)]
    public async Task ApprovedContentPagesExposeContinuationUntilEndOfFile()
    {
        var root = Path.Combine(Path.GetTempPath(), "fk-copilot-pages-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "long.html");
            var content = new string('a', CopilotContentExtractor.MaxPageUtf8Bytes + 100);
            await File.WriteAllTextAsync(path, content);
            var files = new FakeFileService(root);
            files.Seed(new FileSystemEntry
            {
                FullPath = path, Name = "long.html", Size = new FileInfo(path).Length,
                LastModified = File.GetLastWriteTimeUtc(path)
            });
            using var pane = CreateViewModel(files);
            var registry = new AppCapabilityRegistry(
                files: files, pins: null!, search: null!, archives: null!, plugins: null!,
                delivery: null!, tags: null!, changes: null!, remoteConnections: null!,
                appSettings: null!, themes: null!, interactionStyles: null!,
                contentExtractor: new CopilotContentExtractor(null!, null!),
                homeWorkspace: null!, scriptRunner: null!, deliveryController: null!,
                batchRename: null!, batchRenameOperation: null!);

            var firstPlan = await registry.PreviewAsync("file.content", JsonSerializer.Serialize(new { path }), pane);
            Assert.Contains("0 至 51200", firstPlan.Summary);
            var first = (CopilotContentExtractor.Page)(await registry.ExecuteApprovedAsync(firstPlan.Id, pane)).Data!;
            Assert.True(first.HasMore);
            Assert.Equal(CopilotContentExtractor.MaxPageUtf8Bytes, first.NextOffset);

            var secondPlan = await registry.PreviewAsync("file.content",
                JsonSerializer.Serialize(new { path, offset = first.NextOffset }), pane);
            var second = (CopilotContentExtractor.Page)(await registry.ExecuteApprovedAsync(secondPlan.Id, pane)).Data!;
            Assert.False(second.HasMore);
            Assert.Equal(content, first.Text + second.Text);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task BatchRenamePlanUsesExistingPreviewAndRejectsChangedSource()
    {
        var files = new FakeFileService("/tmp/FKFinderCopilotBatchRename");
        var first = Path.Combine(files.HomeDirectory, "a.txt");
        var second = Path.Combine(files.HomeDirectory, "b.txt");
        var stamp = DateTime.UtcNow;
        files.Seed(new FileSystemEntry { FullPath = first, Name = "a.txt", Size = 1, LastModified = stamp });
        files.Seed(new FileSystemEntry { FullPath = second, Name = "b.txt", Size = 1, LastModified = stamp });
        using var pane = CreateViewModel(files);
        var rename = new BatchRenameService(files);
        var history = new FileOperationHistoryService(files);
        var registry = new AppCapabilityRegistry(
            files: files, pins: null!, search: null!, archives: null!, plugins: null!,
            delivery: null!, tags: null!, changes: null!, remoteConnections: null!,
            appSettings: null!, themes: null!, interactionStyles: null!, contentExtractor: null!,
            homeWorkspace: null!, scriptRunner: null!, deliveryController: null!,
            batchRename: rename,
            batchRenameOperation: new MacExplorer.Services.BatchRenameOperationService(
                rename, history, new BackgroundTaskManager(null)));
        var args = JsonSerializer.Serialize(new
        {
            paths = new[] { first, second },
            rule = new { type = "AddPrefix", prefixText = "new-" }
        });
        var plan = await registry.PreviewAsync("file.batch-rename", args, pane);
        Assert.Contains("a.txt → new-a.txt", plan.Summary);
        Assert.Contains("b.txt → new-b.txt", plan.Summary);
        files.Seed(new FileSystemEntry { FullPath = first, Name = "a.txt", Size = 2, LastModified = stamp.AddSeconds(1) });
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.ExecuteApprovedAsync(plan.Id, pane));

        var approved = await registry.PreviewAsync("file.batch-rename", args, pane);
        var result = await registry.ExecuteApprovedAsync(approved.Id, pane);
        Assert.True(result.Success);
        Assert.Equal(2, ((System.Text.Json.JsonElement)JsonSerializer.SerializeToElement(result.Data))
            .GetProperty("SuccessfulItems").GetArrayLength());
        Assert.NotNull(await files.GetEntryAsync(Path.Combine(files.HomeDirectory, "new-a.txt")));
        Assert.True(history.CanUndo);
    }
}
