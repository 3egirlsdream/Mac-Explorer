using System.Globalization;

namespace MacExplorer.Services;

/// <summary>Persisted layout preferences for the workspace sidebar.</summary>
internal static class WorkspaceSidebarPreferences
{
    internal const string WidthKey = "workspace_sidebar_width";
    internal const string OpenKey = "workspace_sidebar_open";

    internal static bool IsOpen(ISettingsService? settings)
        => settings?.Get(OpenKey, true) ?? true;

    internal static void SetOpen(ISettingsService? settings, bool open)
        => settings?.Set(OpenKey, open);

    internal static int GetWidth(ISettingsService? settings)
        => settings?.Get(WidthKey, 0) ?? 0;

    internal static void SetWidthDeferred(ISettingsService? settings, int width)
        => settings?.SetDeferred(WidthKey, width.ToString(CultureInfo.InvariantCulture));
}
