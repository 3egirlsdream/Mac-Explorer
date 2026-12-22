using System;
using Avalonia.Controls;
using Avalonia.Threading;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.Services.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Platforms.MacOS;

public sealed class MacPlatformModule : IPlatformServicesModule
{
    public void RegisterPlatformServices(IServiceCollection services)
    {
        if (DistributionChannel.IsAppStore)
            services.AddSingleton(sp => new SubscriptionService(new StoreKitBridge(), true,
                logger: sp.GetService<ILogger<SubscriptionService>>()));

        services.AddSingleton<MacFileService>();
        services.AddKeyedSingleton<IFileService>("local", (sp, _) => sp.GetRequiredService<MacFileService>());
        services.AddSingleton<IApplicationLauncherService, MacApplicationLauncherService>();
        services.AddSingleton<IContextMenuService, MacContextMenuService>();
        services.AddSingleton<IMetadataService, MacMetadataService>();
        services.AddSingleton<INativeContextMenuService, MacNativeContextMenuService>();
        services.AddSingleton<IQuickLookService, MacQuickLookService>();
        services.AddSingleton<MacExplorer.Services.Preview.INativeEmbeddedPreviewService, Platforms.MacOS.Services.MacEmbeddedPreviewService>();
        services.AddSingleton<IThumbnailService, MacThumbnailService>();
        services.AddSingleton<ICloudDriveService>(sp => new MacCloudDriveService(
            sp.GetService<IBackgroundTaskManager>(),
            sp.GetService<IThumbnailService>()));
        services.AddSingleton<IClipboardService, MacClipboardService>();
        services.AddSingleton<IDragDropService, MacDragDropBridge>();
        services.AddSingleton<IPinyinInitials, MacPinyinInitials>();
        services.AddSingleton<ISearchChangeSource, MacSearchChangeSource>();
        services.AddSingleton<IAirDropService, MacAirDropService>();
        services.AddSingleton<IFinderTagQueryService, MacFinderTagQueryService>();
        services.AddSingleton<IFileTagStore, MacFileTagStore>();
        services.AddSingleton<IImageAnalysisService, MacImageAnalysisService>();
        services.AddSingleton<IPdfTextExtractionService, MacPdfTextExtractionService>();
        services.AddSingleton<IDefaultAppService, MacDefaultAppService>();
        services.AddSingleton<IThemeService, MacThemeService>();
        services.AddSingleton<IDisplayNameService, MacDisplayNameService>();
        services.AddSingleton<IFSEventsWatcher>(sp =>
            new MacFSEventsWatcher(sp.GetRequiredService<IDirectoryChangeNotifier>()));
        services.AddSingleton<IDragDropBridge>(sp => new MacDragDropBridge(
            sp.GetRequiredService<IFileService>(),
            sp.GetRequiredService<IDirectoryChangeNotifier>(),
            sp.GetService<IRemoteFileEditService>(),
            sp.GetService<IRemoteConnectionService>(),
            sp.GetRequiredService<IFileTagService>()));
        services.AddSingleton<IVolumeMonitorService>(sp =>
            new MacVolumeMonitorService(sp.GetRequiredService<IAiTagService>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger<MacVolumeMonitorService>()));
        services.AddSingleton<MacDockMenuService>();
        services.AddSingleton<IWindowChromeAdapter, MacWindowChromeAdapter>();
    }

    public void OnApplicationInitialized(App app)
    {
        var language = App.Services.GetRequiredService<ILocalizationService>();
        NativeMenu.SetMenu(app, ApplicationMenu.Create(language, App.ShowAboutWindow, () => App.ShowMainWindow()));
    }

    public void OnFrameworkInitializationCompleted(App app)
    {
        App.Services.GetRequiredService<FileDeliveryController>().Initialize();
        DispatcherTimer.RunOnce(
            () => App.Services.GetRequiredService<MacDockMenuService>().Register(),
            TimeSpan.FromSeconds(1));
    }
}

public sealed class MacWindowChromeAdapter : IWindowChromeAdapter
{
    public bool PrefersReducedMotion => MacWindowChrome.PrefersReducedMotion;
    public bool UsesRightSideWindowControls => false;
    public double GetDisplayRefreshRate(Window? window) => MacWindowChrome.GetDisplayRefreshRate(window);
    public void PrepareWindow(Window window) => MacWindowChrome.PrepareToShow(window);
    public void ApplyChrome(Window window) => MacWindowChrome.MakeTransparent(window);
    public bool TryToggleMaximize(Window window, bool currentlyMaximized, bool animate, Action<bool>? onCompleted = null)
        => window is Controls.AppWindow appWindow && MacWindowChrome.TryToggleZoom(appWindow, completed => onCompleted?.Invoke(completed));
}
