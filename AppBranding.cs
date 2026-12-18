using System;
using System.Globalization;
using MacExplorer.Services.Impl;

namespace MacExplorer;

public static class AppBranding
{
    public static string Name => GetName(LocalizationService.Current?.Culture ?? CultureInfo.GetCultureInfo("zh-CN"));

    public static string DataDirectoryName => OperatingSystem.IsWindows() ? "MExplorer" : "MacExplorer";

    internal static string GetName(CultureInfo culture)
    {
        if (OperatingSystem.IsWindows())
            return "MExplorer";

        return DistributionChannel.IsAppStore
            ? LocalizationCatalog.Get("app.store_name", culture)
            : "Mac Explorer";
    }
}
