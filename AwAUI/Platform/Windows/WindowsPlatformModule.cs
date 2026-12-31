#if WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.Shared;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Platforms.Windows.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;

namespace MacExplorer.AwAUI.Platform.Windows;

/// <summary>
/// AwAUI Windows backend module reusing the exact same non-UI Platforms/Windows services
/// as the Avalonia MExplorer build for apples-to-apples behavior and benchmarking.
/// </summary>
public sealed class WindowsPlatformModule : IPlatformServicesModule
{
    public void RegisterPlatformServices(IServiceCollection services)
    {
        services.AddSingleton<WindowsFileService>();
        services.AddKeyedSingleton<IFileService>("local", (sp, _) => sp.GetRequiredService<WindowsFileService>());
        services.AddSingleton<IApplicationLauncherService, WindowsApplicationLauncherService>();
        services.AddSingleton<IContextMenuService, WindowsContextMenuService>();
        services.AddSingleton<IMetadataService, WindowsMetadataService>();
        services.AddSingleton<INativeContextMenuService, AwWindowsNativeContextMenuService>();
        services.AddSingleton<OptionalComponentsService>();
        services.AddSingleton<INativeEmbeddedPreviewService, AwWindowsEmbeddedPreviewService>();
        services.AddSingleton<IThumbnailService, WindowsThumbnailService>();
        services.AddSingleton<ICloudDriveService>(NoOpCloudDriveService.Instance);
        services.AddSingleton<IWindowsClipboardBackend, AwWindowsClipboardBackend>();
        services.AddSingleton<IClipboardService, AwWindowsClipboardService>();
        services.AddSingleton<IDragDropService, MacDragDropBridge>();
        services.AddSingleton<IPinyinInitials, EmbeddedPinyinInitials>();
        services.AddSingleton<ISearchChangeSource, WindowsSearchChangeSource>();
        services.AddSingleton<ISmbHostShareService, WindowsSmbHostShareService>();
        services.AddSingleton<IExternalFilenameIndex, WindowsEverythingClient>();
        services.AddSingleton<INtfsIndexProvider>(sp => new WindowsNtfsIndexProvider(sp.GetService<IPinyinInitials>()));
        FolderSizeService.PlatformEnterBackgroundMode = WindowsBackgroundThread.TryEnterBackgroundMode;
        FolderSizeService.PlatformLeaveBackgroundMode = WindowsBackgroundThread.LeaveBackgroundMode;
        services.AddSingleton<IAirDropService, AwWindowsAirDropService>();
        services.AddSingleton<IFinderTagQueryService, AwWindowsFinderTagQueryService>();
        services.AddSingleton<IFileTagStore, AwWindowsFileTagStore>();
        services.AddSingleton<IImageAnalysisService, WindowsImageAnalysisService>();
        services.AddSingleton<IPdfTextExtractionService, AwWindowsPdfTextExtractionService>();
        services.AddSingleton<IDefaultAppService, WindowsDefaultAppService>();
        services.AddSingleton<IThemeService, AwWindowsThemeService>();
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
    }

    public void OnApplicationInitialized(App app) { }

    public void OnFrameworkInitializationCompleted(App app)
    {
        if (RuntimePaths.TestRoot != null)
            return;
        if (App.Services?.GetService<IDefaultAppService>() is WindowsDefaultAppService defaultApp)
            defaultApp.SyncRuntimeHook();
    }
}

internal static class WindowsMetricsBridge
{
    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    public static int SystemDoubleClickIntervalMs
    {
        get
        {
            try
            {
                var ms = GetDoubleClickTime();
                return ms is >= 100 and <= 2000 ? (int)ms : 500;
            }
            catch
            {
                return 500;
            }
        }
    }
}

public sealed class AwWindowsThemeService(ISettingsService settings) : IThemeService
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
        _mode = mode is "light" or "dark" ? mode : "system";
        settings.SetDeferred(ThemeModeKey, _mode);
        ApplyMode(_mode);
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
        if (RuntimePaths.TestRoot != null) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }
}

internal sealed class AwWindowsClipboardBackend : IWindowsClipboardBackend
{
    public uint GetSequenceNumber() => WindowsClipboardNative.GetSequenceNumber();
    public bool HasFiles() => WindowsClipboardNative.HasFiles();
    public bool HasImage() => WindowsClipboardNative.HasImage();
    public bool TryWriteFiles(IReadOnlyList<string> paths, bool isCut) => WindowsClipboardNative.TryWriteFiles(paths, isCut);
    public bool TryWriteText(string text) => WindowsClipboardNative.TryWriteText(text);
    public bool TryWritePngImage(byte[] pngBytes) => WindowsClipboardNative.TryWritePngImage(pngBytes);
    public bool TryReadFiles(out string[] paths, out bool isCut) => WindowsClipboardNative.TryReadFiles(out paths, out isCut);
    public byte[]? TryReadImageAsPng() => WindowsClipboardNative.TryReadImageAsPng();

    public async Task<bool> TryWriteTextFallbackAsync(string text)
    {
        var cb = Avalonia.Platform.Storage.AwHostBridge.MainWindow?.Platform?.Clipboard;
        if (cb == null)
            return false;
        await cb.SetTextAsync(text).ConfigureAwait(false);
        return true;
    }
}

internal sealed class AwWindowsNativeContextMenuService : INativeContextMenuService
{
    public void ShowContextMenu(IReadOnlyList<ContextMenuAction> actions, double webViewX, double webViewY) { }
}

internal sealed class AwWindowsFileTagStore : IFileTagStore
{
    public bool IsSupported => false;
    public Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<NativeFileTag>>([]);
    public Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}

internal sealed class AwWindowsFinderTagQueryService : IFinderTagQueryService
{
    public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);
}

internal sealed class AwWindowsPdfTextExtractionService : IPdfTextExtractionService
{
    public Task<IReadOnlyList<RecognizedText>> ExtractAsync(
        string filePath,
        IProgress<PdfAnalysisProgress>? progress = null,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<RecognizedText>>([]);
}

internal sealed class AwWindowsAirDropService : IAirDropService
{
    public bool IsSupported => false;
    public Task SendAsync(Window? owner, IReadOnlyList<string> paths) => Task.CompletedTask;
}

internal sealed class AwWindowsEmbeddedPreviewService : INativeEmbeddedPreviewService
{
    private readonly Func<bool> _isWindows;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, (bool Found, Guid Clsid)> _resolveClsid;
    private readonly Func<Guid, PreviewRequest, INativeEmbeddedPreviewView?> _createView;

    public AwWindowsEmbeddedPreviewService()
        : this(
            OperatingSystem.IsWindows,
            File.Exists,
            static ext => WindowsPreviewHandlerHost.TryResolveHandlerClsid(ext, out var clsid)
                ? (true, clsid)
                : (false, Guid.Empty),
            static (clsid, request) => new WindowsPreviewHandlerHost.WindowsPreviewHandlerView(
                clsid,
                request.ResolvedPath,
                request.NavigationKeysEnabled,
                request.TargetWidthPx,
                request.TargetHeightPx))
    {
    }

    internal AwWindowsEmbeddedPreviewService(
        Func<bool> isWindows,
        Func<string, bool> fileExists,
        Func<string, (bool Found, Guid Clsid)> resolveClsid,
        Func<Guid, PreviewRequest, INativeEmbeddedPreviewView?> createView)
    {
        _isWindows = isWindows;
        _fileExists = fileExists;
        _resolveClsid = resolveClsid;
        _createView = createView;
    }

    public bool CanPreview(string filePath, string displayExtension, PreviewHostKind hostKind)
    {
        if (!_isWindows() || string.IsNullOrWhiteSpace(filePath))
            return false;

        var normalizedExt = NormalizeExtension(filePath, displayExtension);
        if (string.IsNullOrEmpty(normalizedExt) || PreviewFileClassifier.IsPdf(normalizedExt))
            return false;

        var (found, clsid) = _resolveClsid(normalizedExt);
        return found && clsid != Guid.Empty;
    }

    public Task<INativeEmbeddedPreviewView?> TryCreateAsync(PreviewRequest request, CancellationToken token)
    {
        if (!_isWindows()
            || token.IsCancellationRequested
            || string.IsNullOrWhiteSpace(request.ResolvedPath)
            || !_fileExists(request.ResolvedPath))
        {
            return Task.FromResult<INativeEmbeddedPreviewView?>(null);
        }

        // PDF continues to be rendered by WindowsPdfPages (Windows.Data.Pdf); never route to prevhost.exe.
        var normalizedExt = NormalizeExtension(request.ResolvedPath, request.DisplayExtension);
        if (string.IsNullOrEmpty(normalizedExt) || PreviewFileClassifier.IsPdf(normalizedExt))
            return Task.FromResult<INativeEmbeddedPreviewView?>(null);

        var (found, clsid) = _resolveClsid(normalizedExt);
        if (!found || clsid == Guid.Empty)
            return Task.FromResult<INativeEmbeddedPreviewView?>(null);

        return Task.FromResult(_createView(clsid, request));
    }

    private static string NormalizeExtension(string? filePath, string? displayExtension)
    {
        var ext = !string.IsNullOrWhiteSpace(displayExtension)
            ? displayExtension.Trim()
            : Path.GetExtension(filePath ?? string.Empty);
        if (string.IsNullOrEmpty(ext))
            return string.Empty;
        if (ext[0] != '.')
            ext = "." + ext;
        return ext.ToLowerInvariant();
    }
}
#endif
