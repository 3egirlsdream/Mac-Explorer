using Avalonia.Rendering.Composition;
using MacExplorer.Controls;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class MainWindow
{
    private bool _activateWhenShown;
    private Task? _initialFrameCommit;
    private Task? _initialWindowShow;
    private Task? _prefetchedInitialLoad;

    internal void ShowAndActivate()
    {
        _activateWhenShown = true;
        Show();
    }

    public override void Show()
    {
        if (_initialWindowShow is { IsCompleted: false }) return;
        if (!_initialized) _initialWindowShow = ShowInitialWindowAsync();
        else _ = ShowWithBackgroundAsync();
    }

    private async Task ShowInitialWindowAsync()
    {
        await PrepareInitialFolderTabsAsync();
        if (!_shutdownStarted)
        {
            StartInitialDirectoryPrefetch();
            await ShowWithBackgroundAsync();
        }
    }

    private void StartInitialDirectoryPrefetch()
    {
        if (_vm == null || _preparedFolderTabs != null || _prefetchedInitialLoad != null)
            return;

        var restoreEnabled = App.Services?.GetService<ISettingsService>()?.Get(FolderTabSession.EnabledKey, false) == true;
        var path = string.IsNullOrEmpty(InitialNavigationPath)
            ? (restoreEnabled ? _vm.FileList.GetRestorableDirectoryPath() : null)
            : InitialNavigationPath;
        if (string.IsNullOrEmpty(path) || VirtualPath.IsHomePath(path))
            return;

        if (InitialRevealInParent || File.Exists(path))
        {
            _prefetchedInitialLoad = RevealPathAsync(path);
        }
        else
        {
#if WINDOWS
            if (Directory.Exists(path))
                App.NotifyWindowsShellWindowNavigated(this, path);
#endif
            _prefetchedInitialLoad = LoadInitialPathAsync(path);
        }
    }

    private async Task LoadInitialPathAsync(string path)
    {
        if (_vm == null) return;
        await _vm.FileList.NavigateToAsync(path);
        MacExplorer.Services.Impl.StartupProfiler.Mark("initial_dir_loaded", once: true);
    }

    private Task ShowWithBackgroundAsync()
    {
        if (WindowBackgroundTheme.GetController(this) is { } background)
            return background.ShowWhenReadyAsync(ShowPreparedWindow);
        ShowPreparedWindow();
        return Task.CompletedTask;
    }

    private void ShowPreparedWindow()
    {
        if (_shutdownStarted) return;
        MacExplorer.Services.Impl.StartupProfiler.Mark("show_called", once: true);
        base.Show();
        if (!_activateWhenShown || _shutdownStarted || !IsVisible) return;
        _activateWhenShown = false;
        Activate();
    }

    internal Task WaitForInitialFrameAsync() => _initialFrameCommit ??= CreateInitialFrameCommitTask();

    private Task CreateInitialFrameCommitTask()
    {
        var task = ElementComposition.GetElementVisual(this)?.Compositor.RequestCommitAsync() ?? Task.CompletedTask;
        if (MacExplorer.Services.Impl.StartupProfiler.IsEnabled)
            _ = task.ContinueWith(static _ => MacExplorer.Services.Impl.StartupProfiler.Mark("first_frame_committed", once: true),
                TaskScheduler.Default);
        return task;
    }
}
