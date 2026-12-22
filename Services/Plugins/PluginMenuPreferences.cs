using MacExplorer.Services;

namespace MacExplorer.Services.Plugins;

internal static class PluginMenuPreferences
{
    internal const string GroupInExtensionsKey = "plugin_group_context_menus";

    internal static bool ShouldGroupInExtensions(ISettingsService? settings)
        => settings?.Get(GroupInExtensionsKey, false) ?? false;
}
