using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Search")]
public sealed class GlobalSearchPathViewModelTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    [InlineData("ready", false)]
    [InlineData("ready", true)]
    [InlineData("stale", false)]
    public async Task GlobalSearchExactPathEnterRevealsFile(string state, bool fileUri)
    {
        var root = Directory.CreateTempSubdirectory("MacExplorer_GlobalSearch_");
        try
        {
            using var theme = new FastListTestTheme();
            await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
            var path = Path.Combine(root.FullName, "定位 target #1.txt");
            await File.WriteAllTextAsync(path, "test", TestContext.Current.CancellationToken);
            fixture.Files.Seed(new FileSystemEntry { FullPath = path, Name = Path.GetFileName(path) });
            var viewModel = fixture.Model.FileList;
            var window = fixture.Window;
            var overlay = window.EnsureGlobalSearchOverlayForTesting().FindControl<Border>("GlobalSearchOverlay")!;
            var input = window.EnsureGlobalSearchOverlayForTesting().SearchBox;
            var results = window.EnsureGlobalSearchOverlayForTesting().Results;
            window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(overlay.IsVisible);

            var staleExecuted = false;
            if (state == "stale")
            {
                window.ReplaceGlobalSearchResults([new OmniboxSuggestion(OmniboxSuggestionKind.Command, "Old", "", "old", "", "",
                    ExecuteAction: () => { staleExecuted = true; return Task.CompletedTask; })]);
                results.SelectedIndex = 0;
            }

            input.Text = fileUri ? new Uri(path).AbsoluteUri : path;
            // For stale results press Enter before Avalonia posts TextChanged.
            if (state != "stale") Dispatcher.UIThread.RunJobs();
            if (state == "ready")
            {
                var paths = await new PathOmniboxProvider().GetSuggestionsAsync(viewModel, input.Text,
                    TestContext.Current.CancellationToken);
                window.ReplaceGlobalSearchResults([Assert.Single(paths)]);
                results.SelectedIndex = 0;
            }

            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (viewModel.SelectedEntries.Count == 0 && DateTime.UtcNow < deadline)
                await Task.Delay(10);

            Assert.False(staleExecuted);
            Assert.False(overlay.IsVisible);
            Assert.Equal(root.FullName, viewModel.CurrentPath);
            Assert.Equal(path, Assert.Single(viewModel.SelectedEntries).FullPath);
            Assert.False(viewModel.IsSearchMode);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchEnterStillExecutesSelectedSuggestionForOrdinaryQuery()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
        var window = fixture.Window;
        var overlay = window.EnsureGlobalSearchOverlayForTesting().FindControl<Border>("GlobalSearchOverlay")!;
        var input = window.EnsureGlobalSearchOverlayForTesting().SearchBox;
        var results = window.EnsureGlobalSearchOverlayForTesting().Results;
        window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        Dispatcher.UIThread.RunJobs();
        input.Text = "ordinary query";
        Dispatcher.UIThread.RunJobs();
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Assert.True(overlay.IsVisible);

        var executed = false;
        window.ReplaceGlobalSearchResults([new OmniboxSuggestion(OmniboxSuggestionKind.Command, "Match", "", "match", "", "",
            ExecuteAction: () => { executed = true; return Task.CompletedTask; })]);
        results.SelectedIndex = 0;
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Assert.True(executed);
        Assert.False(overlay.IsVisible);
    }

    private sealed class DeferredSuggestions(Task gate, Action<string> execute) : IOmniboxProvider
    {
        public string Name => "deferred";
        public int Priority => 20;
        public async Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
            MacExplorer.ViewModels.FileListViewModel viewModel, string input, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return [new(OmniboxSuggestionKind.Command, input, "", input, "", "",
                ExecuteAction: () => { execute(input); return Task.CompletedTask; })];
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task EnterDuringDebounceWaitsForLatestResults()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
        var window = fixture.Window;
        var executed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var original = OmniboxService.Providers.ToArray();
        try
        {
            OmniboxService.ClearProviders();
            OmniboxService.RegisterProvider(new DeferredSuggestions(gate.Task, value => executed.TrySetResult(value)));
            var (input, _, _) = ShowGlobalSearchResult(window, new(OmniboxSuggestionKind.Command, "old", "", "old", "", "",
                ExecuteAction: () => { executed.TrySetResult("old"); return Task.CompletedTask; }));
            input.Text = "new";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(executed.Task.IsCompleted);
            gate.SetResult();
            Assert.Equal("new", await executed.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            OmniboxService.ClearProviders();
            foreach (var provider in original) OmniboxService.RegisterProvider(provider);
        }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task GlobalSearchDoubleDDoesNotOpenAndConventionalShortcutsToggle()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
        var window = fixture.Window;
        var overlay = window.EnsureGlobalSearchOverlayForTesting().FindControl<Border>("GlobalSearchOverlay")!;
        var input = window.EnsureGlobalSearchOverlayForTesting().SearchBox;
        window.Focus();
        window.KeyPress(Key.D, RawInputModifiers.None, PhysicalKey.D, null);
        window.KeyPress(Key.D, RawInputModifiers.None, PhysicalKey.D, null);
        Assert.False(overlay.IsVisible);

        window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        window.KeyRelease(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(overlay.IsVisible);
        Assert.Same(input, window.FocusManager!.GetFocusedElement());
        window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        window.KeyRelease(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        Assert.False(overlay.IsVisible);
        window.KeyPress(Key.F, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.F, null);
        window.KeyRelease(Key.F, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.F, null);
        Dispatcher.UIThread.RunJobs();
        Assert.True(overlay.IsVisible);
        window.KeyPress(Key.F, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.F, null);
        window.KeyRelease(Key.F, RawInputModifiers.Meta | RawInputModifiers.Shift, PhysicalKey.F, null);
        Assert.False(overlay.IsVisible);
        window.KeyPress(Key.K, RawInputModifiers.Meta, PhysicalKey.K, null);
        Assert.True(overlay.IsVisible);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Assert.False(overlay.IsVisible);
    }

}
