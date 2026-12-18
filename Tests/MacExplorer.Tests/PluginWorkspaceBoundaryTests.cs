using System.Reflection;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using MacExplorer.PluginSdk;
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
        var route = VirtualPath.BuildPluginPath("com.test.loading", "main");
        var navigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var workspace = new ExplorerWorkspaceView();
        using var cts = new CancellationTokenSource();
        SeedSlot(workspace, vm, route, "com.test.loading", "main", cts: cts);

        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal) { route },
            keepPluginFileLists: new HashSet<FileListViewModel> { vm });

        Assert.False(cts.IsCancellationRequested);
        Assert.Equal(1, workspace.RetainedPluginSurfaceCount);

        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal),
            keepPluginFileLists: new HashSet<FileListViewModel>());

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(0, workspace.RetainedPluginSurfaceCount);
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
        using var cts = new CancellationTokenSource();
        SeedSlot(workspace, vm, route, "com.test.navigation", "main", cts: cts);

        navigation.CurrentPath = Path.Combine(files.HomeDirectory, "normal-folder");
        Invoke(workspace, "UpdateContentVisibility");

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(0, workspace.RetainedPluginSurfaceCount);
    }

    [AvaloniaFact(Explicit = true)]
    public void SwitchingFromPluginTabToAnotherTabKeepsMountedPluginPageAndDisposesOnClose()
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
        var view = CreateHydratingView("com.test.tab-switch", "main");
        SeedSlot(workspace, pluginVm, route, "com.test.tab-switch", "main", view: view);
        SetField(workspace, "_tab", otherTab);

        Invoke(workspace, "UpdateContentVisibility");

        // Switching to another tab keeps the plugin page retained but hidden.
        Assert.Equal(1, workspace.RetainedPluginSurfaceCount);
        Assert.False(view.IsVisible);

        // Closing the plugin tab disposes the retained surface immediately.
        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal),
            keepPluginFileLists: new HashSet<FileListViewModel>());

        Assert.Equal(0, workspace.RetainedPluginSurfaceCount);
    }

    [AvaloniaFact(Explicit = true)]
    public void SwitchingFromLoadingPluginTabToAnotherTabKeepsPendingLoadUntilTabCloses()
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
        SeedSlot(workspace, pluginVm, route, "com.test.load-tab-switch", "main", cts: cts);
        SetField(workspace, "_tab", otherTab);

        Invoke(workspace, "UpdateContentVisibility");

        Assert.False(cts.IsCancellationRequested);
        Assert.Equal(1, workspace.RetainedPluginSurfaceCount);

        // Closing the loading tab cancels immediately.
        workspace.ReleaseUnusedPages(
            keepHome: true,
            keepAi: true,
            keepNetwork: true,
            keepDisk: true,
            keepGit: true,
            keepSettings: true,
            keepPluginRoutes: new HashSet<string>(StringComparer.Ordinal),
            keepPluginFileLists: new HashSet<FileListViewModel>());

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(0, workspace.RetainedPluginSurfaceCount);
    }

    [AvaloniaFact(Explicit = true)]
    public void DisablingPluginDisposesRetainedPluginSurfaceImmediately()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-disable"));
        var route = VirtualPath.BuildPluginPath("com.test.disable", "main");
        var navigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var workspace = new ExplorerWorkspaceView();
        using var cts = new CancellationTokenSource();
        var view = CreateHydratingView("com.test.disable", "main");
        SeedSlot(workspace, vm, route, "com.test.disable", "main", view: view, cts: cts);

        workspace.DisposePluginSurfacesExceptEnabled(new HashSet<string>(StringComparer.Ordinal) { "com.other.plugin" });

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(0, workspace.RetainedPluginSurfaceCount);
    }

    [AvaloniaFact(Explicit = true)]
    public void StagingLaunchBeforeSelectionTriggersSingleLoadWithoutDoubleLaunch()
    {
        var files = new FakeFileService(Path.Combine(Path.GetTempPath(), "fk-plugin-single-launch"));
        var route = VirtualPath.BuildPluginPath("com.test.single", "workspace");
        var navigation = new NavigationViewModel(files)
        {
            CurrentPath = route,
            IsHomePage = false
        };
        using var vm = CreateViewModel(files, navigation: navigation);
        using var tab = new ExplorerTabViewModel(vm) { IsActive = true };
        using var workspace = new ExplorerWorkspaceView();

        var launch = new PendingPluginSurfaceLaunch(
            "com.test.single",
            "workspace",
            Payload: new Dictionary<string, JsonElement>
            {
                ["target"] = JsonSerializer.SerializeToElement("/repo", PluginJsonContext.Default.String)
            });

        // Stage BEFORE attaching tab to workspace (the same sequence MainWindow.OpenPluginSurfaceTabAsync uses).
        vm.StagePendingPluginSurfaceLaunch(launch);
        SetField(workspace, "_tab", tab);

        // Even if UpdateContentVisibility runs twice (e.g. CurrentPath + IsPluginPage), only ONE load fires.
        Invoke(workspace, "UpdateContentVisibility");
        Invoke(workspace, "UpdateContentVisibility");

        Assert.Equal(1, workspace.PluginSurfaceLoadTriggerCount);
    }

    private static PluginSurfaceView CreateHydratingView(string pluginId, string surfaceId)
    {
        var schema = new PluginSurfaceSchema
        {
            SurfaceId = surfaceId,
            Title = "Test Plugin",
            Root = new PluginUiNode { Type = "text", Props = new() { ["text"] = JsonSerializer.SerializeToElement("Hello", PluginJsonContext.Default.String) } }
        };
        return PluginSurfaceView.CreateHydrating(pluginId, "Test Plugin", null, schema, showEmbeddedHeader: true, CancellationToken.None);
    }

    private static void SeedSlot(
        ExplorerWorkspaceView workspace,
        FileListViewModel vm,
        string route,
        string pluginId,
        string surfaceId,
        PluginSurfaceView? view = null,
        CancellationTokenSource? cts = null)
    {
        var map = GetField<Dictionary<FileListViewModel, ExplorerWorkspaceView.PluginTabSurfaceSlot>>(workspace, "_pluginSurfaces")!;
        var slot = new ExplorerWorkspaceView.PluginTabSurfaceSlot
        {
            FileList = vm,
            Route = route,
            PluginId = pluginId,
            SurfaceId = surfaceId,
            View = view,
            LoadCts = cts
        };
        map[vm] = slot;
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
