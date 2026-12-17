namespace MacExplorer.Services;

/// <summary>
/// Constants for virtual/sentinel path prefixes used throughout the app.
/// These represent non-filesystem paths for AI views, tags, archives, etc.
/// </summary>
public static class VirtualPath
{
    /// <summary>Application home view.</summary>
    public const string Network = "__network__";

    public const string Disks = "__disks__";

    /// <summary>Multi-repository Git workspace.</summary>
    public const string Git = "__git__";

    /// <summary>In-tab application settings view.</summary>
    public const string Settings = "__settings__";

    public const string Home = "__home__";

    /// <summary>Prefix for AI view paths: __ai:face:123, __ai:categories, etc.</summary>
    public const string AiPrefix = "__ai:";

    /// <summary>Prefix for archive browsing paths: __archive:/path/to/file.zip#internal/path</summary>
    public const string ArchivePrefix = "__archive:";

    /// <summary>System trash directory path (not a sentinel prefix but related).</summary>
    public const string SystemTrash = "__system_trash__";

    // AI sub-paths
    /// <summary>AI people/face view top-level path.</summary>
    public const string AiPeople = "__ai:people";

    /// <summary>AI categories view top-level path.</summary>
    public const string AiCategories = "__ai:categories";

    /// <summary>AI locations view top-level path.</summary>
    public const string AiLocations = "__ai:locations";

    /// <summary>AI dates view top-level path.</summary>
    public const string AiDates = "__ai:dates";

    /// <summary>AI text search top-level path.</summary>
    public const string AiTextSearch = "__ai:textsearch";

    /// <summary>Prefix for AI face cluster paths: __ai:face:123.</summary>
    public const string AiFacePrefix = "__ai:face:";

    /// <summary>Prefix for AI scene paths: __ai:scene:xxx.</summary>
    public const string AiScenePrefix = "__ai:scene:";

    /// <summary>Prefix for AI object paths: __ai:object:xxx.</summary>
    public const string AiObjectPrefix = "__ai:object:";

    /// <summary>Prefix for AI animal paths: __ai:animal:xxx.</summary>
    public const string AiAnimalPrefix = "__ai:animal:";

    /// <summary>Prefix for AI location paths: __ai:location:xxx.</summary>
    public const string AiLocationPrefix = "__ai:location:";

    /// <summary>Prefix for AI date paths: __ai:date:xxx.</summary>
    public const string AiDatePrefix = "__ai:date:";

    /// <summary>Prefix for remote server paths: __remote:serverId:/path/to/file</summary>
    public const string RemotePrefix = "__remote:";

    /// <summary>Prefix for declarative plugin surface tabs: __plugin:pluginId:surfaceId</summary>
    public const string PluginPrefix = "__plugin:";

    public static bool IsHomePath(string? path) =>
        string.Equals(path, Home, StringComparison.Ordinal);

    public static bool IsRemotePath(string? path) => path != null && path.StartsWith(RemotePrefix, StringComparison.Ordinal);

    public static (string ServerId, string RemotePath) ParseRemotePath(string path)
    {
        var withoutPrefix = path[RemotePrefix.Length..];
        var colonIndex = withoutPrefix.IndexOf(':');
        if (colonIndex < 0) return (withoutPrefix, "/");
        return (withoutPrefix[..colonIndex], withoutPrefix[(colonIndex + 1)..]);
    }

    public static string BuildRemotePath(string serverId, string remotePath)
    {
        var normalized = remotePath.Replace('\\', '/');
        if (!normalized.StartsWith('/')) normalized = "/" + normalized;
        return $"{RemotePrefix}{serverId}:{normalized}";
    }

    public static bool IsPluginPath(string? path)
        => path != null && path.StartsWith(PluginPrefix, StringComparison.Ordinal);

    public static string BuildPluginPath(string pluginId, string surfaceId = "main")
        => $"{PluginPrefix}{pluginId}:{(string.IsNullOrWhiteSpace(surfaceId) ? "main" : surfaceId)}";

    public static bool TryParsePluginPath(string? path, out string pluginId, out string surfaceId)
    {
        pluginId = "";
        surfaceId = "main";
        if (!IsPluginPath(path)) return false;
        var rest = path![PluginPrefix.Length..];
        var colon = rest.IndexOf(':');
        if (colon <= 0)
        {
            if (string.IsNullOrWhiteSpace(rest)) return false;
            pluginId = rest;
            return true;
        }
        pluginId = rest[..colon];
        surfaceId = string.IsNullOrWhiteSpace(rest[(colon + 1)..]) ? "main" : rest[(colon + 1)..];
        return !string.IsNullOrWhiteSpace(pluginId);
    }
}
