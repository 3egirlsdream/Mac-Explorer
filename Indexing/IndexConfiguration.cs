namespace MacExplorer.Indexing;

public class IndexConfiguration
{
    /// <summary>
    /// Directories to exclude from indexing.
    /// </summary>
    public HashSet<string> ExcludedPaths { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "/System",
        "/System/Volumes",
        "/Library",
        "/usr",
        "/bin",
        "/sbin",
        "/var",
        "/var/folders",
        "/private/var",
        "/private/var/folders",
        "/tmp",
        "/private/tmp",
        "/etc",
        "/private/etc",
        "/cores",
        "/.vol",
        "/dev",
        "/.Trashes",
        @"C:\Windows",
        @"C:\$Recycle.Bin",
        @"C:\System Volume Information",
        @"C:\ProgramData\Microsoft",
        @"C:\Recovery"
    };

    private static readonly string[] ExcludedSegments =
    [
        @"\AppData\Local\Temp",
        @"\AppData\Local\Microsoft\Windows\INetCache",
        @"\AppData\Local\Microsoft\Windows\WebCache",
        @"\$Recycle.Bin",
        @"\System Volume Information"
    ];

    /// <summary>
    /// Database file path.
    /// </summary>
    public string DatabasePath { get; set; } = RuntimePaths.DatabasePath;

    public TimeSpan DiagnosticWriteInterval { get; set; } = TimeSpan.FromSeconds(10);
    public TimeSpan OverflowFullScanCooldown { get; set; } = TimeSpan.FromMinutes(10);
    internal TimeSpan DeferredReconcileInterval { get; set; } = TimeSpan.FromHours(24);
    internal TimeSpan DeferredReconcileDelay { get; set; } = TimeSpan.FromMinutes(2);
    internal TimeSpan DirectoryReconcileCooldown { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan ForcedDirectoryReconcileCooldown { get; set; } = TimeSpan.FromSeconds(5);
    internal TimeSpan PermissionRetryInterval { get; set; } = TimeSpan.FromMinutes(10);
    internal TimeSpan EventMergeDelay { get; set; } = TimeSpan.FromMilliseconds(200);
    internal int PendingLimit { get; set; } = 4096;
    internal long PendingBytesLimit { get; set; } = 8 * 1024 * 1024;

    /// <summary>
    /// Check if a path should be indexed.
    /// </summary>
    public bool ShouldIndex(string path)
    {
        foreach (var excluded in ExcludedPaths)
        {
            if (IsPathPrefix(path, excluded))
                return false;
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (var seg in ExcludedSegments)
            {
                if (path.Contains(seg, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Checks whether a descendant <paramref name="path"/> under an explicitly requested <paramref name="root"/>
    /// should be indexed. If <paramref name="root"/> itself is already inside an excluded path (e.g. a user-opened
    /// temp folder or test fixture), exclusions are evaluated only against the relative suffix under <paramref name="root"/>.
    /// </summary>
    public bool ShouldIndexUnderRoot(string root, string path)
    {
        if (ShouldIndex(root))
            return ShouldIndex(path);

        foreach (var excluded in ExcludedPaths)
        {
            if (!IsPathPrefix(root, excluded) && IsPathPrefix(path, excluded))
                return false;
        }

        if (OperatingSystem.IsWindows() && path.Length > root.Length)
        {
            var suffix = path.AsSpan(root.Length);
            foreach (var seg in ExcludedSegments)
            {
                if (suffix.Contains(seg.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return false;
            }
        }
        return true;
    }

    private static bool IsPathPrefix(string path, string prefix)
    {
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        if (path.Length == prefix.Length)
            return true;
        var next = path[prefix.Length];
        return next == '\\' || next == '/';
    }
}
