using MacExplorer.Indexing;

namespace MacExplorer.Services.Search;

/// <summary>
/// Unified traversal and exclusion rules shared by cross-platform .mxi filename indexing
/// (macOS and Windows Tier-3 fallback): skips ~/Library unless explicitly rooted there,
/// keeps macOS bundles as single entries without descending inside, avoids index artifacts,
/// and respects TCC / App Store sandbox authorization boundaries.
/// </summary>
public static class MxiIndexPolicy
{
    public const string UnifiedMxiSettingKey = "search_use_unified_mxi";

    public static readonly HashSet<string> ExcludedDirNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", ".hg", "node_modules", ".cache", ".gradle", "DerivedData",
        ".Spotlight-V100", ".fseventsd", ".Trash", ".Trashes", "$Recycle.Bin", "System Volume Information"
    };

    public static readonly HashSet<string> PackageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".photoslibrary", ".musiclibrary", ".photobooth", ".fcpbundle",
        ".bundle", ".framework", ".plugin", ".appex", ".kext", ".pvm", ".vmwarevm"
    };

    public static bool IsUnifiedMxiEnabled(ISettingsService? settings)
        => settings?.Get(UnifiedMxiSettingKey, true) ?? true;

    public static bool IsPackageDirectory(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot >= name.Length - 1) return false;
        return PackageExtensions.Contains(name[dot..]);
    }

    public static bool IsIndexArtifact(string pathOrName)
    {
        if (string.IsNullOrEmpty(pathOrName)) return false;
        var name = Path.GetFileName(pathOrName);
        if (string.IsNullOrEmpty(name)) return false;
        return name.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".mxi", StringComparison.OrdinalIgnoreCase)
               || name.Contains(".mxi.", StringComparison.OrdinalIgnoreCase)
               || name.Equals("index.db", StringComparison.OrdinalIgnoreCase)
               || name.Equals("index.db-wal", StringComparison.OrdinalIgnoreCase)
               || name.Equals("index.db-shm", StringComparison.OrdinalIgnoreCase)
               || name.Equals("index.db-journal", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExcludedUserLibrary(string root, string path)
    {
        var userLibrary = SearchPath.UserLibrary;
        if (string.IsNullOrEmpty(userLibrary))
            return false;
        if (IsWithin(root, userLibrary))
            return false;
        return IsWithin(path, userLibrary);
    }

    public static bool CanDescend(
        string root,
        string directoryPath,
        string directoryName,
        bool isHidden,
        bool includeHiddenFolders,
        IndexConfiguration config,
        Func<string, bool>? canAccess = null)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return false;
        if (!includeHiddenFolders && isHidden)
            return false;
        if (ExcludedDirNames.Contains(directoryName))
            return false;
        if (IsPackageDirectory(directoryName))
            return false;
        if (IsExcludedUserLibrary(root, directoryPath))
            return false;
        if (!config.ShouldIndexUnderRoot(root, directoryPath))
            return false;
        if (canAccess != null && !canAccess(directoryPath))
            return false;
        return true;
    }

    public static bool IsWithin(string path, string ancestor)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(ancestor))
            return false;
        return Platforms.Abstractions.PlatformPath.IsSameOrChild(path, ancestor);
    }

    /// <summary>
    /// Fast zero-allocation filter for watcher event storms: returns true if any directory segment
    /// under <paramref name="root"/> is excluded (e.g. .git / node_modules) or lies strictly inside a
    /// macOS bundle/package directory (keeping the package directory itself eligible).
    /// </summary>
    public static bool IsExcludedOrInsidePackage(string root, string path)
    {
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path))
            return false;
        if (!IsWithin(path, root) || path.Length <= root.Length)
            return false;

        var rel = path.AsSpan(root.Length).TrimStart(['/', '\\']);
        if (rel.IsEmpty) return false;

        var segLookup = ExcludedDirNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var extLookup = PackageExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

        var pos = 0;
        while (pos < rel.Length)
        {
            while (pos < rel.Length && (rel[pos] == '/' || rel[pos] == '\\')) pos++;
            if (pos >= rel.Length) break;
            var start = pos;
            while (pos < rel.Length && rel[pos] != '/' && rel[pos] != '\\') pos++;
            var seg = rel.Slice(start, pos - start);
            var isLast = pos >= rel.Length;

            if (segLookup.Contains(seg))
                return true;

            if (!isLast)
            {
                var dot = seg.LastIndexOf('.');
                if (dot > 0 && dot < seg.Length - 1 && extLookup.Contains(seg.Slice(dot)))
                    return true;
            }
        }
        return false;
    }
}
