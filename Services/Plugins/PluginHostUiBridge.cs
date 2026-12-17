using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.Views;

namespace MacExplorer.Services.Plugins;

/// <summary>
/// Host-side UI bridge injected into plugin sessions for controlled desktop interactions
/// (folder picker, opening folders in tabs, opening terminal, and test overrides).
/// </summary>
public sealed class PluginHostUiBridge
{
    public Func<string?, CancellationToken, Task<string?>>? PickDirectoryOverride { get; init; }
    public Func<string, CancellationToken, Task>? OpenFolderOverride { get; init; }
    public Func<string, CancellationToken, Task>? OpenTerminalOverride { get; init; }
    public Func<string, string?>? ExecutableResolverOverride { get; init; }

    public Task<string?> PickDirectoryAsync(string? title, CancellationToken token)
    {
        if (PickDirectoryOverride != null) return PickDirectoryOverride(title, token);
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var topLevel = ResolveActiveWindow();
            if (topLevel?.StorageProvider == null) return null;
            var picked = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = string.IsNullOrWhiteSpace(title) ? "选择文件夹" : title,
                AllowMultiple = false
            });
            return picked.FirstOrDefault()?.TryGetLocalPath();
        });
    }

    public Task OpenFolderAsync(string path, CancellationToken token)
    {
        if (OpenFolderOverride != null) return OpenFolderOverride(path, token);
        return Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (ResolveActiveWindow() is MainWindow main)
                await main.OpenNewTabAsync(path);
        });
    }

    public Task OpenTerminalAsync(string path, CancellationToken token)
    {
        if (OpenTerminalOverride != null) return OpenTerminalOverride(path, token);
        var launcher = App.Services?.GetService(typeof(IApplicationLauncherService)) as IApplicationLauncherService;
        if (launcher == null) return Task.CompletedTask;
        return launcher.OpenInTerminalAsync(path);
    }

    private static Window? ResolveActiveWindow()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return null;
        return desktop.Windows.FirstOrDefault(w => w.IsActive) ?? desktop.MainWindow;
    }
}
