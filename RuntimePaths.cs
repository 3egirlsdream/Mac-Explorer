namespace MacExplorer;

/// <summary>Navigation paths and application storage are deliberately separate.</summary>
internal static class RuntimePaths
{
    public const string TestRootVariable = "MACEXPLORER_TEST_ROOT";

    public static string? TestRoot
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(TestRootVariable);
            if (string.IsNullOrWhiteSpace(value)) return null;
            if (!Path.IsPathFullyQualified(value))
                throw new ArgumentException($"{TestRootVariable} must be an absolute path.");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
    }

    public static string HomeDirectory => TestRoot ?? (OperatingSystem.IsMacOS()
        ? Platforms.MacOS.MacSandboxNative.UserHome
        : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    public static string LocalApplicationData => TestRoot is { } root
        ? Path.Combine(root, ".macexplorer")
        : (!DistributionChannel.IsAppStore
            && Environment.GetEnvironmentVariable("MACEXPLORER_DATA_ROOT") is { Length: > 0 } dataRoot
            && Path.IsPathFullyQualified(dataRoot))
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot))
        : OperatingSystem.IsMacOS() ? Platforms.MacOS.MacSandboxNative.StoragePath(false)
        : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string StorageFolderName => OperatingSystem.IsWindows() ? "MExplorer" : "MacExplorer";

    public static string DataDirectory => Path.Combine(LocalApplicationData, StorageFolderName);
    public static string CacheDirectory => TestRoot is { } root
        ? Path.Combine(root, ".macexplorer", "Caches")
        : OperatingSystem.IsMacOS()
            ? Path.Combine(Platforms.MacOS.MacSandboxNative.StoragePath(true), "MacExplorer")
            : Path.Combine(DataDirectory, "Cache");
    public static string BundleExecutableDirectory => AppContext.BaseDirectory;
    private static DirectoryInfo? BundleContentsDirectory
    {
        get
        {
            var executable = new DirectoryInfo(BundleExecutableDirectory);
            return executable.Name == "MacOS" && executable.Parent is { Name: "Contents", Parent: { } app }
                && app.Extension == ".app" ? executable.Parent : null;
        }
    }

    public static string BundleResourceDirectory => BundleContentsDirectory is { } contents
        ? Path.Combine(contents.FullName, "Resources") : BundleExecutableDirectory;
    public static string BundleDirectory => BundleContentsDirectory?.Parent?.FullName ?? BundleExecutableDirectory;
    public static string BundleFrameworkDirectory => BundleContentsDirectory is { } contents
        ? Path.Combine(contents.FullName, "Frameworks") : BundleExecutableDirectory;

    public static string LogDirectory => Path.Combine(DataDirectory, "Logs");
    public static string TemporaryDirectory => OperatingSystem.IsMacOS()
        ? Platforms.MacOS.MacSandboxNative.TemporaryDirectory : Path.GetTempPath();

    // Test isolation takes precedence over an inherited production DB override.
    public static string DatabasePath => TestRoot is { } root
        ? Path.Combine(root, ".macexplorer", "index.db")
        : (!DistributionChannel.IsAppStore ? Environment.GetEnvironmentVariable("MACEXPLORER_DB_PATH") : null)
          ?? Path.Combine(DataDirectory, "index.db");

    public static IReadOnlyList<string> StartupIndexRoots => TestRoot is { } root
        ? [root]
        : DistributionChannel.IsAppStore ? Services.DirectoryAccess.Current.AuthorizedRoots
        : OperatingSystem.IsMacOS() ? ["/Applications", "/System/Applications", HomeDirectory]
        : GetWindowsFixedDriveRoots();

    private static IReadOnlyList<string> GetWindowsFixedDriveRoots()
    {
        try
        {
            var roots = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .Select(d => d.RootDirectory.FullName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (roots.Length > 0)
                return roots;
        }
        catch { }
        return [HomeDirectory];
    }

    public static void PrepareTestRoot()
    {
        if (TestRoot is not { } root) return;
        Directory.CreateDirectory(root);
        foreach (var name in new[] { "Desktop", "Documents", "Downloads", "Pictures", "Music", "Movies" })
            Directory.CreateDirectory(Path.Combine(root, name));
    }

    public static string ResolveSearchRoot(string directory)
    {
        if (TestRoot is not { } root)
        {
            if (DistributionChannel.IsAppStore && directory != "/")
                Services.DirectoryAccess.Current.EnsureAccess(directory);
            return directory;
        }
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (IsWithin(path, root)) return path;
        // “This Mac” remains useful in tests, but covers only the fixture tree.
        if (IsWithin(root, path)) return root;
        throw new ArgumentException("Test searches must stay inside MACEXPLORER_TEST_ROOT.", nameof(directory));
    }

    private static bool IsWithin(string path, string root)
        => Platforms.Abstractions.PlatformPath.IsSameOrChild(path, root);
}
