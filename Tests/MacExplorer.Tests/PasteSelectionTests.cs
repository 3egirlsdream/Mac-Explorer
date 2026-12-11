using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "PasteSelection")]
public sealed class PasteSelectionTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(ViewMode.List, false, false)]
    [InlineData(ViewMode.Grid, false, false)]
    [InlineData(ViewMode.Grid, false, true)]
    [InlineData(ViewMode.Tree, true, false)]
    public async Task PasteSelectsActualOutputsAndRevealsFirstClipboardItem(ViewMode mode, bool cut, bool gallery)
    {
        using var theme = new FastListTestTheme();
        var root = Directory.CreateTempSubdirectory("fkfinder-paste-selection-");
        var target = root.CreateSubdirectory("target").FullName;
        var clipboard = new TagTestClipboard();
        var settings = new InMemorySettingsService();
        var files = new MacFileService();
        using var vm = CreateViewModel(files, clipboardService: clipboard, settingsService: settings,
            navigation: new NavigationViewModel(files) { CurrentPath = target, IsHomePage = false });
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 720, Height = 380, Content = view };
        try
        {
            for (var index = 0; index < 100; index++)
                File.WriteAllText(Path.Combine(target, $"middle-{index:000}.txt"), "");
            var first = Path.Combine(root.FullName, "zzz.txt");
            var second = Path.Combine(root.FullName, "aaa.txt");
            File.WriteAllText(first, "first");
            File.WriteAllText(second, "second");
            if (!cut) File.WriteAllText(Path.Combine(target, "zzz.txt"), "existing");
            if (cut) clipboard.CutFiles([first, second]);
            else clipboard.CopyFiles([first, second]);

            await vm.RefreshAsync();
            vm.SetViewMode(gallery ? ViewMode.Gallery : mode);
            vm.SetSort(SortField.Name, ascending: true);
            window.Show();
            RenderIssue11(window);
            var list = view.FindControl<FastFileList>("FastList")!;
            Assert.Equal(0, list.Offset.Y);

            await vm.PasteAsync();
            RenderIssue11(window);

            var pasted = vm.SelectedEntries.ToArray();
            Assert.Equal(2, pasted.Length);
            Assert.Equal("first", File.ReadAllText(pasted[0].FullPath));
            Assert.Equal("second", File.ReadAllText(pasted[1].FullPath));
            Assert.Equal(pasted[0].FullPath, vm.SelectionAnchorPath);
            if (!cut) Assert.NotEqual("zzz.txt", pasted[0].Name);
            if (gallery)
            {
                var strip = Assert.IsType<ListBox>(view.GalleryFilmstrip);
                Assert.Equal(2, strip.SelectedItems!.Count);
                Assert.Same(pasted[0], strip.SelectedItem);
            }
            else
            {
                Assert.True(list.Offset.Y > 0);
                var firstBounds = list.RowBounds(list.IndexOf(pasted[0]));
                Assert.InRange(firstBounds.Top, -1, list.Viewport.Height);
                Assert.InRange(firstBounds.Bottom, 0, list.Viewport.Height + 1);
            }

            // Switch the shared preference after the view is open.
            settings.Set(FileListViewModel.SelectAfterPasteSettingKey, false);
            var previousOffset = list.Offset.Y;
            var third = Path.Combine(root.FullName, "000.txt");
            File.WriteAllText(third, "third");
            clipboard.CopyFiles([third]);
            await vm.PasteAsync();
            RenderIssue11(window);
            Assert.True(File.Exists(Path.Combine(target, "000.txt")));
            Assert.Equal(pasted.Select(e => e.FullPath).Order(), vm.SelectedEntries.Select(e => e.FullPath).Order());
            Assert.True(list.Offset.Y >= previousOffset - 1);
        }
        finally { window.Close(); root.Delete(true); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SupersedingRefreshRevealsPasteOnlyInItsDestination(bool navigateAway)
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-paste-refresh-");
        try
        {
            var target = root.CreateSubdirectory("target").FullName;
            var other = root.CreateSubdirectory("other").FullName;
            var clipboard = new TagTestClipboard();
            clipboard.CopyFiles([Path.Combine(root.FullName, "item.txt")]);
            var files = new FakeFileService(target);
            foreach (var directory in new[] { target, other })
                files.Seed(new FileSystemEntry { FullPath = Path.Combine(directory, "item.txt"), Name = "item.txt" });
            using var vm = CreateViewModel(files, clipboardService: clipboard);
            var loadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            files.BeforeEnumerate = async (_, token) =>
            {
                if (loadStarted.TrySetResult()) await Task.Delay(Timeout.Infinite, token);
            };

            var paste = vm.PasteAsync();
            await loadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (navigateAway) await vm.NavigateToAsync(other);
            else await vm.RefreshAsync();
            await paste.WaitAsync(TimeSpan.FromSeconds(5));
            if (navigateAway) Assert.Empty(vm.SelectedEntries);
            else Assert.Equal(Path.Combine(target, "item.txt"), Assert.Single(vm.SelectedEntries).FullPath);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public void GeneralSettingsRemembersThePasteToggleWhenReopened()
    {
        using var theme = new FastListTestTheme();
        var root = Directory.CreateTempSubdirectory("fkfinder-paste-settings-");
        var settings = new InMemorySettingsService();
        var previous = App.Services;
        using var http = new HttpClient();
        using var services = new ServiceCollection()
            .AddSingleton(new PhotoLocationConsent(settings, Path.Combine(root.FullName, "consent")))
            .BuildServiceProvider();
        App.Services = services;
        try
        {
            foreach (var expected in new[] { true, false })
            {
                var dialog = new SettingsDialog(new AppUpdateTests.DefaultAppServiceStub(), settings,
                    new AppUpdateTests.ThemeServiceStub(), new AppUpdateTests.TypographyServiceStub(),
                    new AppUpdateTests.OpenWithAppServiceStub(), new AppUpdateService(http));
                try
                {
                    dialog.Show();
                    var tabs = dialog.FindControl<TabControl>("SettingsTabs")!;
                    var files = Assert.Single(tabs.Items.OfType<LazyTabItem>(), p => p.PageKey == "files");
                    tabs.SelectedItem = files;
                    Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                    var toggle = files.FindContentControl<ToggleSwitch>("SelectAfterPasteToggle")!;
                    Assert.Equal(expected, toggle.IsChecked);
                    toggle.IsChecked = !expected;
                    Assert.Equal(!expected, settings.Get(FileListViewModel.SelectAfterPasteSettingKey, expected));
                }
                finally { dialog.Close(); }
            }
        }
        finally { App.Services = previous; root.Delete(true); }
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PasteFromDirectorySearchRevealsDestinationOnlyWhenEnabled(bool enabled)
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-search-paste-");
        try
        {
            var files = new FakeFileService(root.FullName);
            var newPath = Path.Combine(root.FullName, "pasted.txt");
            files.Seed(new FileSystemEntry { FullPath = newPath, Name = "pasted.txt" });
            var clipboard = new TagTestClipboard();
            clipboard.CopyFiles([Path.Combine(root.FullName, "source", "pasted.txt")]);
            var settings = new InMemorySettingsService();
            settings.Set(FileListViewModel.SelectAfterPasteSettingKey, enabled);
            using var vm = CreateViewModel(files, clipboardService: clipboard, settingsService: settings);
            await vm.SearchAsync("unrelated");
            await vm.PasteAsync();
            Assert.Equal(!enabled, vm.IsSearchMode);
            if (enabled) Assert.Equal(newPath, Assert.Single(vm.SelectedEntries).FullPath);
            else Assert.Empty(vm.SelectedEntries);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task PartialPasteSelectsOnlyTheCompletedFile()
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-paste-partial-");
        try
        {
            var target = root.CreateSubdirectory("target").FullName;
            var first = Path.Combine(root.FullName, "one.txt");
            File.WriteAllText(first, "one");
            var clipboard = new TagTestClipboard();
            clipboard.CopyFiles([first, Path.Combine(root.FullName, "missing.txt")]);
            var files = new MacFileService();
            using var vm = CreateViewModel(files, clipboardService: clipboard,
                navigation: new NavigationViewModel(files) { CurrentPath = target, IsHomePage = false });
            await vm.PasteAsync();
            Assert.Equal(Path.Combine(target, "one.txt"), Assert.Single(vm.SelectedEntries).FullPath);
            Assert.Contains("已完成", vm.StatusText);
        }
        finally { root.Delete(true); }
    }
}
