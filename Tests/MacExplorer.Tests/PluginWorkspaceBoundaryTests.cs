using System.Reflection;
using Avalonia.Headless.XUnit;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Plugin")]
public sealed class PluginWorkspaceBoundaryTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public void ClosingUnrelatedTabKeepsInFlightPluginLoadForOpenRoute()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-loading"));
        using var vm = CreateViewModel(files);
        using var workspace = new ExplorerWorkspaceView();
        using var cts = new CancellationTokenSource();
        var route = VirtualPath.BuildPluginPath("com.test.loading", "main");
        SetField(workspace, "_pluginSurfaceLoadCts", cts);
        SetField(workspace, "_pluginSurfaceLoadingFileList", vm);
        SetField(workspace, "_pluginSurfaceLoadingRoute", route);

        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal) { route });

        Assert.False(cts.IsCancellationRequested);
        Assert.Same(vm, GetField<FileListViewModel>(workspace, "_pluginSurfaceLoadingFileList"));
        Assert.Equal(route, GetField<string>(workspace, "_pluginSurfaceLoadingRoute"));

        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal));

        Assert.True(cts.IsCancellationRequested);
        Assert.Null(GetField<FileListViewModel>(workspace, "_pluginSurfaceLoadingFileList"));
    }

    [AvaloniaFact(Explicit = true)]
    public void NavigatingSamePluginTabAwayDisposesMountedPluginPageImmediately()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-navigation"));
        var route = VirtualPath.BuildPluginPath("com.test.navigation", "main");
        var navigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var tab = new ExplorerTabViewModel(vm) { IsActive = true };
        using var workspace = new ExplorerWorkspaceView();
        SetField(workspace, "_tab", tab);
        SetField(workspace, "_pluginSurfaceFileList", vm);
        SetField(workspace, "_activePluginRoute", route);

        navigation.CurrentPath = Path.Combine(files.HomeDirectory, "normal-folder");
        Invoke(workspace, "UpdateContentVisibility");

        Assert.Null(GetField<FileListViewModel>(workspace, "_pluginSurfaceFileList"));
        Assert.Null(GetField<string>(workspace, "_activePluginRoute"));
    }

    [AvaloniaFact(Explicit = true)]
    public void SwitchingFromPluginTabToAnotherTabDisposesMountedPluginPage()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-tab-switch"));
        var route = VirtualPath.BuildPluginPath("com.test.tab-switch", "main");
        var pluginNavigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var pluginVm = CreateViewModel(files, navigation: pluginNavigation);
        var otherFiles = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-tab-other"));
        using var otherVm = CreateViewModel(otherFiles);
        using var otherTab = new ExplorerTabViewModel(otherVm) { IsActive = true };
        using var workspace = new ExplorerWorkspaceView();
        SetField(workspace, "_tab", otherTab);
        SetField(workspace, "_pluginSurfaceFileList", pluginVm);
        SetField(workspace, "_activePluginRoute", route);

        Invoke(workspace, "UpdateContentVisibility");

        Assert.Null(GetField<FileListViewModel>(workspace, "_pluginSurfaceFileList"));
        Assert.Null(GetField<string>(workspace, "_activePluginRoute"));
    }

    [AvaloniaFact(Explicit = true)]
    public void SwitchingFromLoadingPluginTabToAnotherTabCancelsPendingLoad()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-load-tab-switch"));
        var route = VirtualPath.BuildPluginPath("com.test.load-tab-switch", "main");
        var pluginNavigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var pluginVm = CreateViewModel(files, navigation: pluginNavigation);
        var otherFiles = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-load-tab-other"));
        using var otherVm = CreateViewModel(otherFiles);
        using var otherTab = new ExplorerTabViewModel(otherVm) { IsActive = true };
        using var workspace = new ExplorerWorkspaceView();
        using var cts = new CancellationTokenSource();
        SetField(workspace, "_tab", otherTab);
        SetField(workspace, "_pluginSurfaceLoadCts", cts);
        SetField(workspace, "_pluginSurfaceLoadingFileList", pluginVm);
        SetField(workspace, "_pluginSurfaceLoadingRoute", route);

        Invoke(workspace, "UpdateContentVisibility");

        Assert.True(cts.IsCancellationRequested);
        Assert.Null(GetField<FileListViewModel>(workspace, "_pluginSurfaceLoadingFileList"));
        Assert.Null(GetField<string>(workspace, "_pluginSurfaceLoadingRoute"));
    }

    private static T? GetField<T>(object target, string name) where T : class
        => (T?)GetFieldInfo(target.GetType(), name).GetValue(target);

    private static void SetField(object target, string name, object? value)
        => GetFieldInfo(target.GetType(), name).SetValue(target, value);

    private static FieldInfo GetFieldInfo(Type type, string name)
        => type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
           ?? throw new InvalidOperationException($"Missing field: {name}");

    private static void Invoke(object target, string name)
        => (target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing method: {name}")).Invoke(target, null);
}
