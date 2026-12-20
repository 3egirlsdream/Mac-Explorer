namespace MacExplorer.Services.Search;

public enum StartupIndexScope
{
    Custom,
    Default
}

public static class SearchIndexSettings
{
    public const string EnabledKey = "search_startup_index_enabled";
    public const string ScopeKey = "search_startup_index_scope";

    public static bool IsEnabled(ISettingsService? settings)
        => settings?.Get(EnabledKey, false) ?? false;

    public static StartupIndexScope GetScope(ISettingsService? settings)
    {
        var raw = settings?.Get(ScopeKey);
        return string.Equals(raw, "default", StringComparison.OrdinalIgnoreCase)
            ? StartupIndexScope.Default
            : StartupIndexScope.Custom;
    }

    public static void SetEnabled(ISettingsService settings, bool enabled)
        => settings.Set(EnabledKey, enabled);

    public static void SetScope(ISettingsService settings, StartupIndexScope scope)
        => settings.Set(ScopeKey, scope == StartupIndexScope.Default ? "default" : "custom");

    public static IReadOnlyList<string> ResolveStartupRoots(
        ISettingsService? settings,
        IGlobalSearchScopeService? scopeService)
    {
        if (GetScope(settings) == StartupIndexScope.Default)
            return RuntimePaths.StartupIndexRoots;

        if (scopeService == null || scopeService.CustomFolders.Count == 0)
            return [];

        var roots = new List<string>(scopeService.CustomFolders.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in scopeService.CustomFolders)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder))
                continue;
            try
            {
                if (Directory.Exists(folder) && seen.Add(folder))
                    roots.Add(folder);
            }
            catch { }
        }
        return roots;
    }
}
