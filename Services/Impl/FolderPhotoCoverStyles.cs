using MacExplorer.Controls;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

internal static class FolderPhotoCoverStyles
{
    internal const string SettingKey = "folder_photo_cover_style";

    internal static FolderPhotoCoverStyle DefaultForPlatform =>
        OperatingSystem.IsWindows()
            ? FolderPhotoCoverStyle.PortfolioWindowsYellow
            : FolderPhotoCoverStyle.PortfolioMacBlue;

    internal static FolderPhotoCoverStyle Read(ISettingsService? settings)
    {
        var value = settings?.Get(SettingKey);
        if (string.IsNullOrWhiteSpace(value))
            return DefaultForPlatform;
        return value.ToLowerInvariant() switch
        {
            "frosted" => FolderPhotoCoverStyle.Frosted,
            "skeuomorphic" => FolderPhotoCoverStyle.Skeuomorphic,
            "portfolio" => FolderPhotoCoverStyle.Portfolio,
            "portfolio-mac-blue" => FolderPhotoCoverStyle.PortfolioMacBlue,
            "portfolio-windows-yellow" => FolderPhotoCoverStyle.PortfolioWindowsYellow,
            _ => FolderPhotoCoverStyle.Default
        };
    }

    internal static string Value(FolderPhotoCoverStyle style) => style switch
    {
        FolderPhotoCoverStyle.Frosted => "frosted",
        FolderPhotoCoverStyle.Skeuomorphic => "skeuomorphic",
        FolderPhotoCoverStyle.Portfolio => "portfolio",
        FolderPhotoCoverStyle.PortfolioMacBlue => "portfolio-mac-blue",
        FolderPhotoCoverStyle.PortfolioWindowsYellow => "portfolio-windows-yellow",
        _ => "default"
    };

    internal static bool IsPortfolio(FolderPhotoCoverStyle style) => style is
        FolderPhotoCoverStyle.Portfolio or
        FolderPhotoCoverStyle.PortfolioMacBlue or
        FolderPhotoCoverStyle.PortfolioWindowsYellow;

    internal static FrostedFolderTheme ToFrostedTheme(FolderPhotoCoverStyle style) => style switch
    {
        FolderPhotoCoverStyle.PortfolioMacBlue => FrostedFolderTheme.MacBlue,
        FolderPhotoCoverStyle.PortfolioWindowsYellow => FrostedFolderTheme.WindowsYellow,
        _ => FrostedFolderTheme.Warm
    };
}
