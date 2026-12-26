namespace MacExplorer.Services;

public enum FolderSizeUpdatePolicy
{
    Auto,
    ManualOnly
}

public static class FolderSizeSettings
{
    public const string EnabledKey = "folder_size_enabled";
    public const string PolicyKey = "folder_size_policy";
    public const string IncludeNetworkKey = "folder_size_include_network";
    public const string BulkChangeCountKey = "folder_size_bulk_change_count";
    public const string BulkChangeRatioKey = "folder_size_bulk_change_ratio";
    public const string StaleMinutesKey = "folder_size_stale_minutes";
    public const string WorkSliceMsKey = "folder_size_work_slice_ms";
    public const string RestMsKey = "folder_size_rest_ms";
    public const string SlowRestMsKey = "folder_size_slow_rest_ms";
    public const string ShowHiddenSmbSharesKey = "smb_show_hidden_shares";

    public const int DefaultBulkChangeCount = 50;
    public const double DefaultBulkChangeRatio = 0.05;
    public const int DefaultMinRatioChangeCount = 20;
    public const int DefaultRatioItemFloor = 100;
    public const int DefaultStaleMinutes = 120;
    public const int DefaultWorkSliceMs = 10;
    public const int DefaultRestMs = 120;
    public const int DefaultSlowRestMs = 250;
    public const int DefaultMaxRestMs = 1000;
    public const int DefaultBulkDebounceSeconds = 30;

    public static bool IsEnabled(ISettingsService? settings)
        => settings?.Get(EnabledKey, false) ?? false;

    public static void SetEnabled(ISettingsService settings, bool enabled)
        => settings.Set(EnabledKey, enabled);

    public static FolderSizeUpdatePolicy GetPolicy(ISettingsService? settings)
    {
        var raw = settings?.Get(PolicyKey);
        return string.Equals(raw, "manual", StringComparison.OrdinalIgnoreCase)
            ? FolderSizeUpdatePolicy.ManualOnly
            : FolderSizeUpdatePolicy.Auto;
    }

    public static void SetPolicy(ISettingsService settings, FolderSizeUpdatePolicy policy)
        => settings.Set(PolicyKey, policy == FolderSizeUpdatePolicy.ManualOnly ? "manual" : "auto");

    public static bool IncludeNetwork(ISettingsService? settings)
        => settings?.Get(IncludeNetworkKey, false) ?? false;

    public static int GetBulkChangeCount(ISettingsService? settings)
        => Math.Clamp(settings?.Get(BulkChangeCountKey, DefaultBulkChangeCount) ?? DefaultBulkChangeCount, 10, 5000);

    public static double GetBulkChangeRatio(ISettingsService? settings)
        => Math.Clamp(settings?.Get(BulkChangeRatioKey, DefaultBulkChangeRatio) ?? DefaultBulkChangeRatio, 0.01, 0.9);

    public static TimeSpan GetStaleThreshold(ISettingsService? settings)
        => TimeSpan.FromMinutes(Math.Clamp(settings?.Get(StaleMinutesKey, DefaultStaleMinutes) ?? DefaultStaleMinutes, 5, 24 * 60));

    public static int GetWorkSliceMs(ISettingsService? settings)
        => Math.Clamp(settings?.Get(WorkSliceMsKey, DefaultWorkSliceMs) ?? DefaultWorkSliceMs, 4, 50);

    public static int GetRestMs(ISettingsService? settings)
        => Math.Clamp(settings?.Get(RestMsKey, DefaultRestMs) ?? DefaultRestMs, 20, 1000);

    public static int GetSlowRestMs(ISettingsService? settings)
        => Math.Clamp(settings?.Get(SlowRestMsKey, DefaultSlowRestMs) ?? DefaultSlowRestMs, GetRestMs(settings), 2000);

    public static bool ShowHiddenSmbShares(ISettingsService? settings)
        => settings?.Get(ShowHiddenSmbSharesKey, false) ?? false;

    public static void SetShowHiddenSmbShares(ISettingsService settings, bool show)
        => settings.Set(ShowHiddenSmbSharesKey, show);
}
