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
    internal const string MigrationKey = "search_startup_index_migration_v1";

    public static bool IsEnabled(ISettingsService? settings)
        => settings?.Get(EnabledKey, false) ?? false;

    internal static void MigrateLegacyMacOSDefaultIfNeeded(ISettingsService? settings)
    {
        if (!OperatingSystem.IsMacOS()
            || settings is not Impl.SettingsService concreteSettings
            || settings.Get(MigrationKey) != null)
            return;

        if (concreteSettings.InitialKeyCount > 0 && settings.Get(EnabledKey) == null)
        {
            // Preserve 2.0.38 automatic background startup indexing for upgrading macOS users.
            SetEnabled(settings, true);
            if (settings.Get(ScopeKey) == null)
                SetScope(settings, StartupIndexScope.Default);
        }
        settings.Set(MigrationKey, "1");
    }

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
        IGlobalSearchScopeService? scopeService, bool verifyDirectories = true)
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
                if ((!verifyDirectories || Directory.Exists(folder)) && seen.Add(folder))
                    roots.Add(folder);
            }
            catch { }
        }
        return roots;
    }
}
