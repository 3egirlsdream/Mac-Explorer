using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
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
        services.AddSingleton<INativeEmbeddedPreviewService, MacEmbeddedPreviewService>();
        services.AddSingleton<IThumbnailService, MacThumbnailService>();
        services.AddSingleton<ICloudDriveService>(sp => new MacCloudDriveService(
            sp.GetService<IBackgroundTaskManager>(),
            sp.GetService<IThumbnailService>()));
        services.AddSingleton<IClipboardService, MacClipboardService>();
        services.AddSingleton<IDragDropService, MacDragDropBridge>();
        services.AddSingleton<IPinyinInitials, MacPinyinInitials>();
        services.AddSingleton<ISearchChangeSource, MacSearchChangeSource>();
        services.AddSingleton<IAirDropService, AirDropBridge>();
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
    }

    public void OnApplicationInitialized(App app) { }
    public void OnFrameworkInitializationCompleted(App app) { }
}

public sealed class MacThemeService(ISettingsService settings) : IThemeService
{
    public const string ThemeModeKey = "theme_mode";
    private string _mode = "system";

    public bool IsDarkMode { get; private set; }
    public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

    public void Initialize()
    {
        _mode = settings.Get(ThemeModeKey) ?? "system";
        ApplyMode(_mode);
    }

    public string GetThemeMode() => _mode;

    public void SetThemeMode(string mode)
    {
        _mode = mode;
        settings.Set(ThemeModeKey, mode);
        ApplyMode(mode);
    }

    private void ApplyMode(string mode)
    {
        var dark = mode switch
        {
            "dark" => true,
            "light" => false,
            _ => DetectSystemDarkMode()
        };
        IsDarkMode = dark;
        if (Application.Current != null)
            Application.Current.ActualThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        ThemeChanged?.Invoke(this, new ThemeChangedEventArgs { IsDarkMode = dark });
    }

    private static bool DetectSystemDarkMode()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            var cls = objc_getClass("NSUserDefaults");
            var defaults = objc_msgSend(cls, sel_registerName("standardUserDefaults"));
            var key = objc_msgSend_str(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), "AppleInterfaceStyle");
            var val = objc_msgSend_ptr(defaults, sel_registerName("stringForKey:"), key);
            if (val == IntPtr.Zero) return false;
            var utf8 = objc_msgSend(val, sel_registerName("UTF8String"));
            return Marshal.PtrToStringUTF8(utf8)?.Contains("Dark", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch { return false; }
    }

    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr objc_getClass(string name);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr sel_registerName(string name);
    [DllImport("/usr/lib/libobjc.A.dylib")] private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr sel);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr objc_msgSend_str(IntPtr receiver, IntPtr sel, string arg);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr objc_msgSend_ptr(IntPtr receiver, IntPtr sel, IntPtr arg);
}

internal sealed class MacEmbeddedPreviewService : INativeEmbeddedPreviewService
{
    public bool CanPreview(string filePath, string displayExtension, PreviewHostKind hostKind) => false;
    public Task<INativeEmbeddedPreviewView?> TryCreateAsync(PreviewRequest request, CancellationToken token)
        => Task.FromResult<INativeEmbeddedPreviewView?>(null);
}
