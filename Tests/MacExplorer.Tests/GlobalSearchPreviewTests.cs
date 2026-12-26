using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Search")]
public sealed class GlobalSearchPreviewViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchFixedPreviewTracksSelectionKeepsInputFocusAndReleasesOnClose()
    {
        var root = Directory.CreateTempSubdirectory("FKFinder_SearchPreview_");
        using var theme = new FastListTestTheme();
        try
        {
            await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
                configureServices: services => services.AddSingleton<IFileService>(new FakeFileService(root.FullName)));
            foreach (var asset in new[] { "ThemeTokens", "Styles", "ComponentStyles" })
                fixture.Window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri($"avares://MacExplorer/Assets/{asset}.axaml")));
            fixture.Window.Width = 1000;
            var file = new FileSystemEntry
            {
                FullPath = Path.Combine(root.FullName, "a.txt"), Name = "a.txt", Extension = ".txt"
            };
            await File.WriteAllTextAsync(file.FullPath, "selected preview content");
            var (input, results, row) = ShowGlobalSearchResult(fixture.Window,
                new(OmniboxSuggestionKind.Result, file.Name, file.FullPath, file.FullPath, AppIcons.File, "#777777", file));
            var originalPath = fixture.Model.FileList.CurrentPath;
            var host = fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewHost;
            await WaitForPreviewAsync(() => host.Content is SuperPreviewView);
            var preview = Assert.IsType<SuperPreviewView>(host.Content);
            var text = preview.FindControl<TextBox>("PreviewText")!;
            await WaitForPreviewAsync(() => text.Text == "selected preview content");
            Assert.True(input.IsKeyboardFocusWithin);
            Assert.Equal(originalPath, fixture.Model.FileList.CurrentPath);
            Assert.Empty(fixture.Model.FileList.SelectedEntries);
            Assert.False(preview.FindControl<Border>("PreviewListCard")!.IsVisible);
            Assert.False(preview.FindControl<Grid>("PreviewHeader")!.IsVisible);
            Assert.Null(preview.FindControl<Grid>("PreviewMetadata"));
            var panel = fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewPanel;
            var searchPanel = fixture.Window.EnsureGlobalSearchOverlayForTesting().Panel;
            var previewHeader = fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewHeader;
            Assert.True(previewHeader.IsVisible);
            Assert.InRange(searchPanel.Bounds.Width, 950, 980);
            Assert.True(panel.Bounds.Width > 450, $"Expected enlarged preview width > 450, got {panel.Bounds.Width}");
            Assert.True(host.Bounds.Height > 240, $"Expected stretched preview host height > 240, got {host.Bounds.Height}");
            Assert.True(panel.Bounds.Width > results.Bounds.Width);
            fixture.Window.Width = fixture.Window.MinWidth;
            fixture.Window.Height = fixture.Window.MinHeight;
            fixture.Window.UpdateLayout();
            var origin = searchPanel.TranslatePoint(default, fixture.Window)!.Value;
            Assert.True(origin.X >= 0 && origin.X + searchPanel.Bounds.Width <= fixture.Window.Bounds.Width);
            Assert.True(origin.Y >= 0 && origin.Y + searchPanel.Bounds.Height <= fixture.Window.Bounds.Height);
            Assert.True(panel.TranslatePoint(default, fixture.Window)!.Value.X
                > results.TranslatePoint(default, fixture.Window)!.Value.X + results.Bounds.Width);
            Assert.Null(fixture.Window.FindControl<ComboBox>("GlobalSearchPreviewSizeCombo"));

            var second = new FileSystemEntry
            {
                FullPath = Path.Combine(root.FullName, "b.txt"), Name = "b.txt", Extension = ".txt"
            };
            await File.WriteAllTextAsync(second.FullPath, "second content");
            fixture.Window.ReplaceGlobalSearchResults([(OmniboxSuggestion)results.Items[0]!,
                new(OmniboxSuggestionKind.Result, second.Name, second.FullPath, second.FullPath, AppIcons.File, "#777777", second)]);
            fixture.Window.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            await WaitForPreviewAsync(() => text.Text == "second content");
            Assert.Same(preview, host.Content);
            Assert.True(input.IsKeyboardFocusWithin);
            Assert.Equal(originalPath, fixture.Model.FileList.CurrentPath);

            fixture.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Assert.Null(fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewHost.Content);
            Assert.False(preview.IsVisible);
            Assert.True(string.IsNullOrEmpty(text.Text));
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchHighlightsMatchedKeywordsInResultListAndClearsOnClose()
    {
        var root = Directory.CreateTempSubdirectory("FKFinder_SearchHighlight_");
        using var theme = new FastListTestTheme();
        try
        {
            await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
            foreach (var asset in new[] { "ThemeTokens", "Styles", "ComponentStyles" })
                fixture.Window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri($"avares://MacExplorer/Assets/{asset}.axaml")));
            var file = new FileSystemEntry
            {
                FullPath = Path.Combine(root.FullName, "AI-Report-2026.pdf"), Name = "AI-Report-2026.pdf", Extension = ".pdf"
            };
            await File.WriteAllTextAsync(file.FullPath, "pdf");
            var view = fixture.Window.EnsureGlobalSearchOverlayForTesting();
            var (_, results, row) = ShowGlobalSearchResult(fixture.Window,
                new(OmniboxSuggestionKind.Result, file.Name, file.FullPath, file.FullPath, AppIcons.File, "#777777", file));
            view.SetHighlightQuery("report");
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();

            var title = row.GetVisualDescendants().OfType<TextBlock>()
                .First(tb => MacExplorer.Controls.SearchHighlight.GetText(tb) == file.Name);
            Assert.NotNull(title.Inlines);
            var highlighted = Assert.Single(title.Inlines!.OfType<Avalonia.Controls.Documents.Run>(), run => run.Background != null);
            Assert.Equal("Report", highlighted.Text);

            var openFull = view.OpenFullPreviewButton;
            await WaitForPreviewAsync(() => view.PreviewHeader.IsVisible);
            Assert.True(openFull.IsVisible);

            view.SetHighlightQuery(null);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(file.Name, title.Text);
            Assert.True(title.Inlines == null || title.Inlines.Count == 0);
            Assert.NotNull(results);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchLocateSelectsFileAndEnterStillLaunchesIt()
    {
        var root = Directory.CreateTempSubdirectory("FKFinder_SearchLocate_");
        using var theme = new FastListTestTheme();
        var launcher = new BundleTestLauncher();
        try
        {
            await using var fixture = await TabCacheFixture.CreateAsync(entries: 0, launcherService: launcher);
            var file = new FileSystemEntry
            {
                FullPath = Path.Combine(root.FullName, "target.txt"), Name = "target.txt", Extension = ".txt"
            };
            await File.WriteAllTextAsync(file.FullPath, "test");
            fixture.Files.Seed(file);
            var suggestion = new OmniboxSuggestion(OmniboxSuggestionKind.Result,
                file.Name, file.FullPath, file.FullPath, AppIcons.File, "#777777", file);
            var (_, _, row) = ShowGlobalSearchResult(fixture.Window, suggestion);
            var locate = Assert.Single(row.GetVisualDescendants().OfType<Button>());
            locate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitForPreviewAsync(() => fixture.Model.FileList.SelectedEntries.Count == 1);
            Assert.Equal(root.FullName, fixture.Model.FileList.CurrentPath);
            Assert.Equal(file.FullPath, fixture.Model.FileList.SelectedEntries[0].FullPath);
            Assert.Empty(launcher.Opened);

            ShowGlobalSearchResult(fixture.Window, suggestion);
            fixture.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Assert.Equal(file.FullPath, Assert.Single(launcher.Opened));
            Assert.Equal(root.FullName, fixture.Model.FileList.CurrentPath);
            Assert.False(fixture.Window.FindControl<Border>("GlobalSearchOverlay")!.IsVisible);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchFixedFolderUsesSharedContentListAndCommandsClearPreview()
    {
        var root = Directory.CreateTempSubdirectory("FKFinder_SearchFolder_");
        using var theme = new FastListTestTheme();
        try
        {
            var files = new FakeFileService(root.FullName);
            files.Seed(new FileSystemEntry { FullPath = Path.Combine(root.FullName, "child.txt"), Name = "child.txt" });
            await using var fixture = await TabCacheFixture.CreateAsync(entries: 0,
                configureServices: services => services.AddSingleton<IFileService>(files));
            var (_, _, row) = ShowGlobalSearchResult(fixture.Window,
                new(OmniboxSuggestionKind.Path, root.Name, root.FullName, root.FullName, AppIcons.File, "#777777"));
            await WaitForPreviewAsync(() => fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewHost.Content is SuperPreviewView);
            var preview = Assert.IsType<SuperPreviewView>(fixture.Window.EnsureGlobalSearchOverlayForTesting().PreviewHost.Content);
            await WaitForPreviewAsync(() => preview.FindControl<ListBox>("ItemsList")!.ItemCount == 1);
            Assert.Equal("child.txt", Assert.IsType<FileSystemEntry>(Assert.Single(preview.FindControl<ListBox>("ItemsList")!.Items)).Name);
            Assert.True(preview.FindControl<Border>("PreviewListCard")!.IsVisible);
            Assert.False(preview.FindControl<Border>("PreviewCard")!.IsVisible);

            fixture.Window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            var (_, _, commandRow) = ShowGlobalSearchResult(fixture.Window,
                new(OmniboxSuggestionKind.Command, "command", "", "command", AppIcons.File, "#777777"));
            Assert.False(Assert.Single(commandRow.GetVisualDescendants().OfType<Button>()).IsVisible);
            Assert.False(preview.IsVisible);
            Assert.Empty(preview.FindControl<ListBox>("ItemsList")!.Items);
        }
        finally { root.Delete(true); }
    }

}

public abstract partial class FileListViewModelTestBase
{
    protected static (TextBox Input, ListBox Results, Grid Row) ShowGlobalSearchResult(
        MainWindow window, OmniboxSuggestion suggestion)
    {
        window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        Dispatcher.UIThread.RunJobs();
        var view = window.EnsureGlobalSearchOverlayForTesting();
        var input = view.SearchBox;
        var results = view.Results;
        window.ReplaceGlobalSearchResults([suggestion]);
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        var row = Assert.Single(results.GetVisualDescendants().OfType<Grid>(),
            control => control.Classes.Contains("global-search-result"));
        return (input, results, row);
    }

}
