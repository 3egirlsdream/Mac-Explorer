using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "NavigationHistory")]
public sealed class NavigationHistoryTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    public async Task GoHomeRecordsHistorySoBackReturnsToPreviousDirectory()
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-nav-home-");
        try
        {
            var documents = Directory.CreateDirectory(Path.Combine(root.FullName, "Documents")).FullName;
            var downloads = Directory.CreateDirectory(Path.Combine(root.FullName, "Downloads")).FullName;
            var files = new FakeFileService(root.FullName);
            var navigation = new NavigationViewModel(files);
            using var vm = CreateViewModel(files, navigation: navigation);
            vm.PrepareInitialDirectoryView();

            await vm.NavigateToAsync(documents);
            await vm.NavigateToAsync(downloads);
            vm.GoHome();
            var historyAfterHome = navigation.HistoryCount;
            vm.GoHome();

            Assert.True(vm.IsHomePage);
            Assert.Equal(historyAfterHome, navigation.HistoryCount);
            Assert.True(vm.CanGoBack);
            Assert.False(vm.CanGoForward);

            await vm.NavigateBackAsync();
            Assert.False(vm.IsHomePage);
            Assert.Equal(downloads, vm.CurrentPath);
            Assert.True(vm.CanGoBack);
            Assert.True(vm.CanGoForward);

            await vm.NavigateBackAsync();
            Assert.False(vm.IsHomePage);
            Assert.Equal(documents, vm.CurrentPath);
            Assert.False(vm.CanGoBack);

            await vm.NavigateForwardAsync();
            Assert.Equal(downloads, vm.CurrentPath);

            await vm.NavigateForwardAsync();
            Assert.True(vm.IsHomePage);
            Assert.Equal(string.Empty, vm.CurrentPath);
            Assert.False(vm.CanGoForward);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task NavigatingFromInitialHomeRecordsHomeInBackHistory()
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-nav-initial-home-");
        try
        {
            var downloads = Directory.CreateDirectory(Path.Combine(root.FullName, "Downloads")).FullName;
            var files = new FakeFileService(root.FullName);
            using var vm = CreateViewModel(files, navigation: new NavigationViewModel(files));

            Assert.True(vm.IsHomePage);
            Assert.False(vm.CanGoBack);

            await vm.NavigateToAsync(downloads);
            Assert.False(vm.IsHomePage);
            Assert.Equal(downloads, vm.CurrentPath);
            Assert.True(vm.CanGoBack);

            await vm.NavigateBackAsync();
            Assert.True(vm.IsHomePage);
            Assert.False(vm.CanGoBack);
            Assert.True(vm.CanGoForward);

            await vm.NavigateForwardAsync();
            Assert.False(vm.IsHomePage);
            Assert.Equal(downloads, vm.CurrentPath);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact]
    public async Task MouseSideButtonBackFromHomeReturnsToDownloadsAndDoesNotTriggerSidebarWhenDisabled()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(entries: 0);
        var root = fixture.Files.HomeDirectory;
        var documents = Directory.CreateDirectory(Path.Combine(root, "Documents")).FullName;
        var downloads = Directory.CreateDirectory(Path.Combine(root, "Downloads")).FullName;
        var fileList = fixture.Model.FileList;

        await fileList.NavigateToAsync(documents);
        await fileList.NavigateToAsync(downloads);
        fileList.GoHome();
        Dispatcher.UIThread.RunJobs();
        Assert.True(fileList.IsHomePage);

        var center = new Point(fixture.Window.Bounds.Width / 2, fixture.Window.Bounds.Height / 2);
        fixture.Window.MouseDown(center, MouseButton.XButton1, RawInputModifiers.XButton1MouseButton);
        fixture.Window.MouseUp(center, MouseButton.XButton1, RawInputModifiers.None);
        await WaitUntilAsync(() => !fileList.IsHomePage && fileList.CurrentPath == downloads);

        Assert.False(fileList.IsHomePage);
        Assert.Equal(downloads, fileList.CurrentPath);

        fixture.Window.MouseDown(center, MouseButton.XButton2, RawInputModifiers.XButton2MouseButton);
        fixture.Window.MouseUp(center, MouseButton.XButton2, RawInputModifiers.None);
        await WaitUntilAsync(() => fileList.IsHomePage);
        Assert.True(fileList.IsHomePage);

        // Drain back history until CanGoBack is false, then press XButton1 directly over the Documents sidebar item.
        while (fileList.CanGoBack)
            await fileList.NavigateBackAsync();
        await fileList.NavigateToAsync(downloads);
        // Reset back history to only Downloads via BrowseOnly-like initial state isn't needed; just verify while CanGoBack is false
        // after opening a fresh tab directly at Downloads.
        var freshTab = fixture.AddTab();
        freshTab.FileList.PrepareInitialDirectoryView();
        await freshTab.FileList.NavigateToAsync(downloads);
        fixture.Model.SelectedTab = freshTab;
        Dispatcher.UIThread.RunJobs();
        Assert.False(freshTab.FileList.CanGoBack);

        var sidebar = fixture.Workspaces[freshTab].GetVisualDescendants().OfType<FinderSidebarView>().Single();
        var documentsItem = sidebar.FindControl<Border>("DocumentsItem")!;
        var point = documentsItem.TranslatePoint(
            new Point(documentsItem.Bounds.Width / 2, documentsItem.Bounds.Height / 2),
            fixture.Window);
        Assert.NotNull(point);

        fixture.Window.MouseDown(point.Value, MouseButton.XButton1, RawInputModifiers.XButton1MouseButton);
        fixture.Window.MouseUp(point.Value, MouseButton.XButton1, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(downloads, freshTab.FileList.CurrentPath);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 60 && !condition(); i++)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
