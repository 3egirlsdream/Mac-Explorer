using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.Shared;
using MacExplorer.Platforms.Windows.Services;
using MacExplorer.Services;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Platforms.Windows;

public sealed class WindowsPlatformModule : IPlatformServicesModule
{
    public void RegisterPlatformServices(IServiceCollection services)
    {
        services.AddSingleton<WindowsFileService>();
        services.AddKeyedSingleton<IFileService>("local", (sp, _) => sp.GetRequiredService<WindowsFileService>());
        services.AddSingleton<IApplicationLauncherService, WindowsApplicationLauncherService>();
        services.AddSingleton<IContextMenuService, WindowsContextMenuService>();
        services.AddSingleton<IMetadataService, WindowsMetadataService>();
        services.AddSingleton<INativeContextMenuService, WindowsNativeContextMenuService>();
        services.AddSingleton<MacExplorer.Services.Impl.OptionalComponentsService>(sp =>
            new MacExplorer.Services.Impl.OptionalComponentsService(
                customQuickLookPathProvider: () => sp.GetService<ISettingsService>()
                    ?.Get(MacExplorer.Services.Impl.OptionalComponentsService.CustomQuickLookPathSettingKey)));
        services.AddSingleton<IQuickLookService>(sp =>
            new WindowsQuickLookService(sp.GetRequiredService<MacExplorer.Services.Impl.OptionalComponentsService>()));
        services.AddSingleton<IThumbnailService, WindowsThumbnailService>();
        services.AddSingleton<ICloudDriveService>(MacExplorer.Services.Impl.NoOpCloudDriveService.Instance);
        services.AddSingleton<IClipboardService, WindowsClipboardService>();
        services.AddSingleton<IDragDropService, MacDragDropBridge>();
        services.AddSingleton<IPinyinInitials, EmbeddedPinyinInitials>();
        services.AddSingleton<ISearchChangeSource, WindowsSearchChangeSource>();
        services.AddSingleton<IAirDropService, WindowsAirDropService>();
        services.AddSingleton<IFinderTagQueryService, WindowsFinderTagQueryService>();
        services.AddSingleton<IFileTagStore, WindowsFileTagStore>();
        services.AddSingleton<IImageAnalysisService, WindowsImageAnalysisService>();
        services.AddSingleton<IPdfTextExtractionService, WindowsPdfTextExtractionService>();
        services.AddSingleton<IDefaultAppService, WindowsDefaultAppService>();
        services.AddSingleton<IThemeService, WindowsThemeService>();
        services.AddSingleton<IDisplayNameService, WindowsDisplayNameService>();
        services.AddSingleton<IFSEventsWatcher>(sp =>
            new WindowsDirectoryWatcher(sp.GetRequiredService<IDirectoryChangeNotifier>()));
        services.AddSingleton<IDragDropBridge>(sp => new MacDragDropBridge(
            sp.GetRequiredService<IFileService>(),
            sp.GetRequiredService<IDirectoryChangeNotifier>(),
            sp.GetService<IRemoteFileEditService>(),
            sp.GetService<IRemoteConnectionService>(),
            sp.GetRequiredService<IFileTagService>()));
        services.AddSingleton<IVolumeMonitorService, WindowsVolumeMonitorService>();
        services.AddSingleton<IWindowChromeAdapter, WindowsWindowChromeAdapter>();
    }

    public void OnApplicationInitialized(App app)
    {
    }

    public void OnFrameworkInitializationCompleted(App app)
    {
        if (App.Services?.GetService<IDefaultAppService>() is WindowsDefaultAppService defaultApp)
        {
            defaultApp.SyncRuntimeHook();
            if (app.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Exit += (_, _) => defaultApp.Dispose();
        }
    }
}
