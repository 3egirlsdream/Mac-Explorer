using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "UIVisualRedesign")]
public sealed class UIVisualRedesignViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task InitialDirectorySkipsUnusedPagesAndNavigationStillLoadsNormally()
    {
        var root = Directory.CreateTempSubdirectory("fkfinder-initial-directory-");
        try
        {
            var files = new FakeFileService(root.FullName);
            files.Seed(new() { FullPath = Path.Combine(root.FullName, "fixture.txt"), Name = "fixture.txt" });
            var navigation = new NavigationViewModel(files);
            using var vm = CreateViewModel(files, navigation: navigation);
            vm.PrepareInitialDirectoryView();
            Assert.False(vm.IsHomePage);
            Assert.Empty(vm.CurrentPath);
            Assert.Equal(0, files.EnumerateDirectoryCallCount);
            using var tab = new ExplorerTabViewModel(vm);
            using var workspace = new ExplorerWorkspaceView { DataContext = tab };
            foreach (var name in new[] { "HomeViewHost", "NetworkViewHost", "AiViewHost", "InfoPanelHost" })
                Assert.Null(workspace.FindControl<ContentControl>(name)!.Content);
            await vm.NavigateToAsync(files.HomeDirectory);
            Assert.Contains(vm.Entries, entry => entry.Name == "fixture.txt");
            Assert.False(vm.CanGoBack);
        }
        finally { root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public void WorkspaceCreatesHomeOnDemandAndReusesItAfterNavigatingAway()
    {
        var files = new FakeFileService("/tmp/FKFinderLazyHome");
        var navigation = new NavigationViewModel(files) { IsHomePage = false };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var tab = new ExplorerTabViewModel(vm);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var host = workspace.FindControl<ContentControl>("HomeViewHost")!;
        Assert.Null(host.Content);
        navigation.IsHomePage = true;
        var home = Assert.IsType<HomeView>(host.Content);
        Assert.True(home.IsVisible);
        navigation.IsHomePage = false;
        Assert.False(home.IsVisible);
        navigation.IsHomePage = true;
        Assert.Same(home, host.Content);
        Assert.True(home.IsVisible);
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(1000)]
    [InlineData(1280)]
    public void HomeShortcutsFocusTheOnlyVisibleInputAndRestoreDirectoryChrome(double width)
    {
        var files = new FakeFileService("/tmp/FKFinderVisualTests");
        var navigation = new NavigationViewModel(files) { IsHomePage = true };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var tab = new ExplorerTabViewModel(vm);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var window = new Window { Width = width, Height = 800, Content = workspace };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var home = Assert.IsType<HomeView>(workspace.FindControl<ContentControl>("HomeViewHost")!.Content);
            var centralInput = home.FindControl<TextBox>("HomeSearchBox")!;
            var navigationRow = workspace.FindControl<Grid>("NavigationRow")!;
            Assert.False(navigationRow.IsVisible);
            Assert.Equal(0, ((Grid)navigationRow.Parent!).RowDefinitions[0].ActualHeight);
            Assert.False(workspace.FindControl<Border>("ToolbarSurface")!.IsVisible);
            Assert.False(workspace.FindControl<Border>("StatusBar")!.IsVisible);
            Assert.False(workspace.FindControl<Grid>("SearchHost")!.IsVisible);
            workspace.FocusPathInput();
            Dispatcher.UIThread.RunJobs();
            Assert.True(centralInput.IsFocused);
            workspace.TogglePageSearch();
            Assert.True(centralInput.IsFocused);
            Assert.False(workspace.FindControl<Grid>("SearchHost")!.IsVisible);

            navigation.IsHomePage = false;
            Dispatcher.UIThread.RunJobs();
            Assert.True(navigationRow.IsVisible);
            Assert.Equal(40, ((Grid)navigationRow.Parent!).RowDefinitions[0].ActualHeight);
            Assert.True(workspace.FindControl<Border>("ToolbarSurface")!.IsVisible);
            Assert.True(workspace.FindControl<Border>("StatusBar")!.IsVisible);
            workspace.TogglePageSearch();
            Assert.True(workspace.FindControl<TextBox>("SearchBox")!.IsFocused);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public void DensePaneNavigationAndExpandedSearchStayInsideTheWorkspace()
    {
        using var vm = CreateViewModel(new FakeFileService("/tmp/FKFinderVisualTests"));
        using var tab = new ExplorerTabViewModel(vm);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab, ForceCompact = true };
        var window = new Window { Width = 400, Height = 800, Content = workspace };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var breadcrumb = workspace.FindControl<BreadcrumbBar>("BreadcrumbControl")!;
            var toggle = workspace.FindControl<Button>("SearchToggleButton")!;
            var pathRight = breadcrumb.TranslatePoint(new Point(breadcrumb.Bounds.Width, 0), workspace)!.Value.X;
            var toggleLeft = toggle.TranslatePoint(default, workspace)!.Value.X;
            Assert.True(pathRight <= toggleLeft);
            Assert.True(toggleLeft + toggle.Bounds.Width <= workspace.Bounds.Width);
            workspace.TogglePageSearch();
            Dispatcher.UIThread.RunJobs();
            var input = workspace.FindControl<TextBox>("SearchBox")!;
            var inputRight = input.TranslatePoint(new Point(input.Bounds.Width, 0), workspace)!.Value.X;
            Assert.True(inputRight <= workspace.Bounds.Width);
            Assert.True(input.Bounds.Width > 40);
            Assert.True(input.IsFocused);
            Assert.False(breadcrumb.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task ClearingSearchAlsoClearsItsOldStatusSummary()
    {
        using var vm = CreateViewModel(new FakeFileService("/tmp/FKFinderVisualTests"));
        vm.StatusText = "搜索 old — 找到 0 项";
        vm.SearchScopePath = "/tmp/FKFinderVisualTests";
        await vm.ExitSearchAsync();
        Assert.Equal(string.Empty, vm.StatusText);
        Assert.Equal(string.Empty, vm.SearchScopePath);
    }

    [AvaloniaFact(Explicit = true)]
    public void ToolbarSelectionActionsStayInSyncWithTheirCompactMenuEntries()
    {
        using var vm = CreateViewModel(new FakeFileService("/tmp/FKFinderVisualTests"));
        var toolbar = new FinderToolbar { DataContext = vm };
        var window = new Window { Width = 600, Height = 100, Content = toolbar };
        window.Show();
        try
        {
            foreach (var selected in new[] { false, true, false })
            {
                vm.SelectedEntries.Clear();
                if (selected)
                    vm.SelectedEntries.Add(new MacExplorer.Models.FileSystemEntry
                        { FullPath = "/tmp/FKFinderVisualTests/test.txt", Name = "test.txt" });
                Dispatcher.UIThread.RunJobs();
                foreach (var action in new[] { "Cut", "Copy", "Delete" })
                {
                    var primary = toolbar.FindControl<Button>(action + "Button")!;
                    var overflow = toolbar.FindControl<Button>(action + "OverflowButton")!;
                    Assert.Equal(selected, primary.IsEnabled);
                    Assert.Equal(selected, overflow.IsEnabled);
                }
                foreach (var action in new[] { "Cut", "Copy", "Paste", "Delete", "Home" })
                {
                    var primary = toolbar.FindControl<Button>(action + "Button")!;
                    var overflow = toolbar.FindControl<Button>(action + "OverflowButton")!;
                    Assert.False(string.IsNullOrWhiteSpace(ToolTip.GetTip(primary) as string));
                    Assert.Equal(ToolTip.GetTip(primary), ToolTip.GetTip(overflow));
                    Assert.Equal(primary.IsEnabled, overflow.IsEnabled);
                    Assert.Same(vm, primary.DataContext);
                    Assert.Same(vm, overflow.DataContext);
                }
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public void ReadFailureDoesNotRenderAsAnEmptyFolderAndClearsOnRecovery()
    {
        using var vm = CreateViewModel(new FakeFileService("/tmp/FKFinderVisualTests"));
        var list = new FileListView { DataContext = vm };
        var window = new Window { Width = 600, Height = 400, Content = list };
        window.Show();
        try
        {
            vm.ReadErrorMessage = "没有读取权限";
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("无法读取此位置", list.FindControl<TextBlock>("EmptyStateText")!.Text);
            Assert.Equal("没有读取权限", list.FindControl<TextBlock>("EmptyStateHint")!.Text);
            Assert.True(list.FindControl<Button>("RetryReadButton")!.IsVisible);
            vm.ReadErrorMessage = string.Empty;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("此文件夹为空", list.FindControl<TextBlock>("EmptyStateText")!.Text);
            Assert.False(list.FindControl<Button>("RetryReadButton")!.IsVisible);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task CustomWorkspacePagesHideNavigationBarAndKeepBuiltInActionsAccessible()
    {
        using var theme = new FastListTestTheme();
        var files = new FakeFileService("/tmp/FKFinderCustomPages");
        using var vm = CreateViewModel(files);
        using var tab = new ExplorerTabViewModel(vm);
        using var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var window = new Window { Width = 1280, Height = 800, Content = workspace };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var toolbarHost = workspace.FindControl<Border>("ToolbarMaterialHost")!;
            var navigationRow = workspace.FindControl<Grid>("NavigationRow")!;

            await vm.NavigateToAsync(VirtualPath.Git);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(toolbarHost.IsVisible);
            Assert.False(navigationRow.IsVisible);
            var gitView = Assert.IsType<GitWorkspaceView>(workspace.FindControl<ContentControl>("GitWorkspaceViewHost")!.Content);
            Assert.NotNull(gitView.FindControl<Button>("GitRefreshAllButton"));
            Assert.NotNull(gitView.FindControl<Button>("GitPullAllButton"));
            Assert.NotNull(gitView.FindControl<Button>("GitAddRepositoryButton"));
            Assert.NotNull(gitView.FindControl<Button>("CompactGitRefreshAllButton"));
            Assert.NotNull(gitView.FindControl<Button>("CompactGitPullAllButton"));
            Assert.NotNull(gitView.FindControl<Button>("CompactGitAddRepositoryButton"));

            await vm.NavigateToAiViewCommand.ExecuteAsync(AiViewMode.TextSearch);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.False(toolbarHost.IsVisible);
            Assert.False(navigationRow.IsVisible);
            var aiView = Assert.IsType<AiView>(workspace.FindControl<ContentControl>("AiViewHost")!.Content);
            Assert.True(aiView.FindControl<Button>("AiRefreshButton")!.IsEffectivelyVisible);
            workspace.FocusPathInput();
            Dispatcher.UIThread.RunJobs();
            Assert.True(aiView.FindControl<TextBox>("AiSearchBox")!.IsFocused);

            await vm.NavigateToAiViewCommand.ExecuteAsync(AiViewMode.People);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(toolbarHost.IsVisible);
            Assert.True(navigationRow.IsVisible);

            await vm.NavigateToAsync(files.HomeDirectory);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.True(toolbarHost.IsVisible);
            Assert.True(navigationRow.IsVisible);
        }
        finally { window.Close(); }
    }

}

[Trait("Kind", "UI")]
[Trait("Area", "UIVisualRedesign")]
public sealed class UIVisualButtonTests
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData("ghost", "InteractionHoverBrush", false)]
    [InlineData("ghost", "InteractionHoverBrush", true)]
    [InlineData("primary", "AccentHoverBrush", false)]
    [InlineData("danger", "DangerHoverBrush", false)]
    public void SemanticButtonColorsReachTheFluentPresenterWithoutFocusLayoutShift(
        string buttonClass, string hoverResource, bool dark)
    {
        var button = new Button { Content = "确认", Width = 120, Height = 36 };
        button.Classes.Add(buttonClass);
        var window = new Window
        {
            Width = 240, Height = 120, Content = button,
            RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
        };
        window.Styles.Add(new FluentTheme());
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var presenter = button.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_ContentPresenter");
            var bounds = presenter.Bounds;
            button.Focus(NavigationMethod.Tab);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(bounds, presenter.Bounds);
            Assert.NotNull(button.FocusAdorner);
            var point = button.TranslatePoint(new Point(60, 18), window)!.Value;
            window.MouseMove(point);
            Dispatcher.UIThread.RunJobs();
            AssertBrush(window, hoverResource, presenter.Background);
            window.MouseDown(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            AssertBrush(window, hoverResource, presenter.Background);
            window.MouseUp(point, MouseButton.Left);
        }
        finally { window.Close(); }
    }

    private static void AssertBrush(Window window, string key, IBrush? actual)
    {
        Assert.True(window.TryFindResource(key, window.ActualThemeVariant, out var expected));
        Assert.Equal(Assert.IsAssignableFrom<ISolidColorBrush>(expected).Color,
            Assert.IsAssignableFrom<ISolidColorBrush>(actual).Color);
    }

}
