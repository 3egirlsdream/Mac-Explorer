using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

public partial class GitStatusService : IGitStatusService, IDisposable, IIdleMemoryCache, IMemoryDiagnosticSource
{
    internal const int CacheEntryLimit = 16;
    internal const long CacheByteLimit = 8L * 1024 * 1024;
    private readonly object _cacheSync = new();
    private bool _disposed;
    private static long Size(GitRepoStatus status) => 128L + status.RepoRoot.Length * 2L
        + status.FileStatuses.Keys.Sum(path => 80L + path.Length * 2L)
        + status.PathStates.Values.Sum(state => 80L + state.Path.Length * 2L + (state.OriginalPath?.Length ?? 0) * 2L);
    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState()
    {
        if (!Monitor.TryEnter(_cacheSync)) return new("git-status", 0, Owners: 0, Skipped: 1);
        try { return new("git-status", _cache.Count, _cache.Values.Sum(DiagnosticSize)); }
        finally { Monitor.Exit(_cacheSync); }
    }
    private static long DiagnosticSize(GitRepoStatus status)
    {
        long lengths = 0; var sampled = 0;
        foreach (var path in status.FileStatuses.Keys)
        {
            lengths += path.Length;
            if (++sampled == 32) break;
        }
        return 128L + status.RepoRoot.Length * 2L + status.FileStatuses.Count * (80L + (sampled == 0 ? 0 : lengths * 2 / sampled))
            + status.PathStates.Count * 80L;
    }
    internal static readonly string[] StoreGitCandidates =
    [
        "/Library/Developer/CommandLineTools/usr/bin/git",
        "/Applications/Xcode.app/Contents/Developer/usr/bin/git",
        "/opt/homebrew/bin/git",
        "/usr/local/bin/git"
    ];
    private const string SystemGit = "/usr/bin/git";
    private static readonly object _systemGitSync = new();
    private static string? _cachedSystemGit;
    private static bool _systemGitResolved;
    private static volatile Lazy<(string Path, string Version)?> _storeGit = new(FindStoreGit);
    internal static string? CurrentStoreGitPath => DistributionChannel.IsAppStore ? _storeGit.Value?.Path : null;
    internal static string NullDevicePath => OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
    private readonly ConcurrentDictionary<string, GitRepoStatus> _cache = new(PlatformPath.Comparer);

    internal static string? ResolveSystemGit()
    {
        if (DistributionChannel.IsAppStore) return null;
        lock (_systemGitSync)
        {
            if (_systemGitResolved && (_cachedSystemGit == null || File.Exists(_cachedSystemGit))) return _cachedSystemGit;
            CacheSystemGit(ProbeSystemGit()?.Path);
            return _cachedSystemGit;
        }
    }

    internal static IReadOnlyList<string> BuildGitCandidates(string? pathEnv, char pathSeparator, string executableName,
        IEnumerable<string> fallbackDirectories, Func<string, string, string> combine)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(pathSeparator == ';' ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        void Add(string rawDirectory)
        {
            var directory = rawDirectory.Trim().Trim('"');
            if (directory.Length == 0 || !seen.Add(directory)) return;
            candidates.Add(combine(directory, executableName));
        }
        if (!string.IsNullOrEmpty(pathEnv))
            foreach (var directory in pathEnv.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries)) Add(directory);
        foreach (var directory in fallbackDirectories) Add(directory);
        return candidates;
    }

    private static IReadOnlyList<string> GetSystemGitCandidates()
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (OperatingSystem.IsWindows())
            return BuildGitCandidates(pathEnv, Path.PathSeparator, "git.exe", GetWindowsGitFallbackDirectories(), Path.Combine);

        return BuildGitCandidates(pathEnv, Path.PathSeparator, "git", GetMacGitFallbackDirectories(), Path.Combine)
            .Where(path => !string.Equals(path, SystemGit, StringComparison.Ordinal))
            .ToArray();
    }

    private static IEnumerable<string> GetWindowsGitFallbackDirectories()
    {
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return Path.Combine(programFiles, "Git", "cmd");
            yield return Path.Combine(programFiles, "Git", "bin");
        }
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86)) yield return Path.Combine(programFilesX86, "Git", "cmd");
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData)) yield return Path.Combine(localAppData, "Programs", "Git", "cmd");
    }

    private static IEnumerable<string> GetMacGitFallbackDirectories()
    {
        yield return "/opt/homebrew/bin";
        yield return "/usr/local/bin";
        var developerDirectory = ReadProcessOutput(new ProcessStartInfo("/usr/bin/xcode-select", "--print-path"), 5000)?.Trim();
        if (!string.IsNullOrEmpty(developerDirectory)) yield return Path.Combine(developerDirectory, "usr", "bin");
        yield return "/Library/Developer/CommandLineTools/usr/bin";
        yield return "/Applications/Xcode.app/Contents/Developer/usr/bin";
    }

    private static (string Path, string Version)? ProbeSystemGit() => FindAvailableGit(
        GetSystemGitCandidates().Where(File.Exists), path => RunGitProcess(path, null, "version"));

    private static void CacheSystemGit(string? path)
    {
        _cachedSystemGit = path;
        _systemGitResolved = true;
    }
    private readonly ILogger<GitStatusService>? _logger;
    private FileSystemWatcher? _watcher;
    private string? _watchedRepo;

    public GitStatusService(ILoggerFactory? loggerFactory = null)
    {
        _logger = loggerFactory?.CreateLogger<GitStatusService>();
        MemoryCacheMaintenance.Register(this); MemoryDiagnostics.Register(this);
    }

    public Task<GitRepoStatus?> GetRepoStatusAsync(string directoryPath)
    {
        return Task.Run(() => GetRepoStatus(directoryPath));
    }

    private GitRepoStatus? GetRepoStatus(string directoryPath)
    {
        try
        {
            var repoRoot = FindGitRoot(directoryPath);
            if (repoRoot == null) return null;

            if (_cache.TryGetValue(repoRoot, out var cached) && cached.IsValid)
                return cached;

            var statuses = new Dictionary<string, GitFileStatus>(StringComparer.Ordinal);
            var states = new Dictionary<string, GitPathState>(StringComparer.Ordinal);
            if (!RunGitStatus(repoRoot, statuses, states)) return null;

            var result = new GitRepoStatus
            {
                RepoRoot = repoRoot,
                FileStatuses = statuses,
                PathStates = states,
                LastUpdated = DateTime.UtcNow
            };

            lock (_cacheSync)
            {
                if (_disposed) return result;
                CacheStatus(result);
                WatchRepo(repoRoot);
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to get Git status for {Path}", directoryPath);
            return null;
        }
    }

    private static string? FindGitRoot(string path)
    {
        var dir = Path.GetFullPath(path);
        while (dir != null)
        {
            var gitPath = Path.Combine(dir, ".git");
            if (DistributionChannel.IsAppStore &&
                (!DirectoryAccess.Current.CanAccess(dir) || !DirectoryAccess.Current.CanAccess(gitPath))) return null;
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
                return dir;
            var parent = Path.GetDirectoryName(dir);
            if (parent == dir) break;
            dir = parent!;
        }
        return null;
    }

    private static bool RunGitStatus(string repoRoot, Dictionary<string, GitFileStatus> statuses, Dictionary<string, GitPathState> states)
    {
        var output = RunGitCommand(repoRoot, "status");
        if (output == null) return false;
        foreach (var state in ParsePathStates(output))
        {
            var path = state.Path.TrimEnd('/');
            states[path] = state with { Path = path };
            var status = ParsePorcelainStatus(new string([state.Index, state.WorkTree]));
            if (status != GitFileStatus.Unmodified) statuses[path] = status;
        }
        return true;
    }

    /// <summary>Get all ignored paths under repoRoot using git ls-files. Returns set of ignored relative paths (no trailing slashes).</summary>
    public static HashSet<string> GetIgnoredPaths(string repoRoot)
    {
        var ignored = new HashSet<string>(StringComparer.Ordinal);

        var output = RunGitCommand(repoRoot, "ignored");
        if (string.IsNullOrEmpty(output)) return ignored;

        foreach (var raw in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // Unquote paths with non-ASCII chars (git quotes as "octal-escaped")
            var path = raw.StartsWith('"') ? UnquotePath(raw) : raw;
            // Strip trailing slash from directories
            if (path.EndsWith('/'))
                path = path[..^1];
            ignored.Add(path);
        }

        return ignored;
    }

    /// <summary>Get untracked (non-ignored) paths under repoRoot. Returns set of relative paths (no trailing slashes).</summary>
    public static HashSet<string> GetUntrackedPaths(string repoRoot)
    {
        var untracked = new HashSet<string>(StringComparer.Ordinal);

        var output = RunGitCommand(repoRoot, "untracked");
        if (string.IsNullOrEmpty(output)) return untracked;

        foreach (var raw in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var path = raw.StartsWith('"') ? UnquotePath(raw) : raw;
            if (path.EndsWith('/'))
                path = path[..^1];
            untracked.Add(path);
        }

        return untracked;
    }

    internal static Task<string?> CheckAvailabilityAsync() => Task.Run(() =>
    {
        if (DistributionChannel.IsAppStore)
        {
            var installation = FindStoreGit();
            _storeGit = new(() => installation);
            return installation?.Version;
        }

        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return null;
        var systemInstallation = ProbeSystemGit();
        lock (_systemGitSync) CacheSystemGit(systemInstallation?.Path);
        return systemInstallation?.Version;
    });

    private static (string Path, string Version)? FindStoreGit() => FindAvailableGit(
        StoreGitCandidates.Where(File.Exists), path => RunGitProcess(path, null, "version"));

    internal static (string Path, string Version)? FindAvailableGit(IEnumerable<string> candidates, Func<string, string?> getVersion)
    {
        const string prefix = "git version ";
        foreach (var path in candidates)
        {
            var output = getVersion(path)?.Trim();
            if (output?.StartsWith(prefix, StringComparison.Ordinal) == true)
                return (path, output[prefix.Length..]);
        }
        return null;
    }

    internal static bool HasExternalGitConfiguration(string? output)
    {
        if (output == null) return true;
        // Git emits all scopes in precedence order, including overridden values.
        var effective = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\n');
            if (separator <= 0) return true;
            effective[entry[..separator]] = entry[(separator + 1)..];
        }
        return effective.Values.Any(value => value.Length != 0);
    }

    private static string? RunGitCommand(string repoRoot, string operation)
    {
        try
        {
            if (DistributionChannel.IsAppStore &&
                (!DirectoryAccess.Current.CanAccess(repoRoot) || !DirectoryAccess.Current.CanAccess(Path.Combine(repoRoot, ".git")))) return null;
            var executable = DistributionChannel.IsAppStore ? _storeGit.Value?.Path : ResolveSystemGit();
            // Filters and partial clones may start external programs or fetch
            // missing objects. They cannot supply a passive Store decoration.
            if (DistributionChannel.IsAppStore && executable != null && operation == "status"
                && HasExternalGitConfiguration(RunGitProcess(executable, repoRoot, "filters"))) return null;
            return executable == null ? null : RunGitProcess(executable, repoRoot, operation);
        }
        catch { return null; }
    }

    private static string? RunGitProcess(string executable, string? repoRoot, string operation)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = DistributionChannel.IsAppStore
                    ? Path.Combine(RuntimePaths.BundleExecutableDirectory, "MacExplorer.Git") : executable
            };
            // The Store helper enters the repository after resolving its bookmarks.
            if (repoRoot != null && !DistributionChannel.IsAppStore) psi.WorkingDirectory = repoRoot;
            if (DistributionChannel.IsAppStore)
            {
                psi.ArgumentList.Add(executable);
                psi.ArgumentList.Add(repoRoot ?? "-");
                psi.ArgumentList.Add(operation);
                if (repoRoot != null) DirectoryAccess.Current.ConfigureHelper(psi, repoRoot, Path.Combine(repoRoot, ".git"));
            }
            else
            {
                string[] arguments = operation switch
                {
                    "status" => ["status", "--porcelain", "-z"],
                    "ignored" => ["ls-files", "-o", "-i", "--exclude-standard", "-z", "--directory"],
                    "untracked" => ["ls-files", "-o", "--exclude-standard", "-z", "--directory"],
                    _ => ["--version"]
                };
                foreach (var argument in arguments) psi.ArgumentList.Add(argument);
            }

            return ReadProcessOutput(psi, DistributionChannel.IsAppStore && repoRoot == null ? 1000 : 5000,
                allowExitCodeOne: operation == "filters");
        }
        catch { return null; }
    }

    private static string? ReadProcessOutput(ProcessStartInfo start, int timeoutMs, bool allowExitCodeOne = false)
    {
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.StandardOutputEncoding = Encoding.UTF8;
        start.StandardErrorEncoding = Encoding.UTF8;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        try
        {
            using var proc = Process.Start(start);
            if (proc == null) return null;

            var outputTask = proc.StandardOutput.ReadToEndAsync();
            var errorTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); }
                catch { }
                return null;
            }

            if (!Task.WaitAll([outputTask, errorTask], 1000)) return null;
            return proc.ExitCode == 0 || allowExitCodeOne && proc.ExitCode == 1 ? outputTask.Result : null;
        }
        catch { return null; }
    }

    private static string UnquotePath(string quoted)
    {
        // Git quotes non-ASCII paths as "\xxx\yyy..." (octal UTF-8)
        // Strip surrounding quotes and decode
        var inner = quoted[1..^1]; // remove leading/trailing "
        using var ms = new MemoryStream();
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 3 <= inner.Length)
            {
                // Parse 3-digit octal
                var octal = inner.Substring(i + 1, 3);
                if (octal.All(c => c >= '0' && c <= '7'))
                {
                    ms.WriteByte(Convert.ToByte(octal, 8));
                    i += 3;
                    continue;
                }
            }
            var b = (byte)inner[i];
            ms.WriteByte(b);
        }
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static GitFileStatus ParsePorcelainStatus(string xy)
    {
        var (x, y) = (xy[0], xy[1]);
        return (x, y) switch
        {
            ('U', _) or (_, 'U') or ('A', 'A') or ('D', 'D') => GitFileStatus.Conflicted,
            ('?', '?') => GitFileStatus.Untracked,
            ('!', _) or (_, '!') => GitFileStatus.Ignored,
            ('R', _) or (_, 'R') => GitFileStatus.Renamed,
            ('A', _) or ('C', _) => GitFileStatus.Added,
            ('D', _) or (_, 'D') => GitFileStatus.Deleted,
            ('M', _) => GitFileStatus.Staged,
            (_, 'M') => GitFileStatus.Modified,
            _ => GitFileStatus.Unmodified
        };
    }

    public void InvalidateCache(string repoRoot) => _cache.TryRemove(repoRoot, out _);

    internal void CacheStatus(GitRepoStatus result)
    {
        lock (_cacheSync)
        {
            _cache[result.RepoRoot] = result;
            var bytes = _cache.Values.Sum(Size);
            foreach (var oldest in _cache.Values.OrderBy(status => status.LastUpdated).ToArray())
            {
                if (_cache.Count <= CacheEntryLimit && bytes <= CacheByteLimit) break;
                if (_cache.TryRemove(oldest.RepoRoot, out _)) bytes -= Size(oldest);
            }
        }
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        lock (_cacheSync)
            foreach (var (key, status) in _cache.Where(pair => pair.Value.LastUpdated < unusedBefore)) _cache.TryRemove(key, out _);
    }

    private void WatchRepo(string repoRoot)
    {
        if (_watchedRepo == repoRoot) return;
        _watcher?.Dispose();
        _watchedRepo = repoRoot;
        if (!Directory.Exists(repoRoot)) return;
        try
        {
            // Watch the working tree (not .git) so file edits invalidate the cache,
            // while .git-internal changes (refs, HEAD) don't cause a feedback loop.
            _watcher = new FileSystemWatcher(repoRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            _watcher.Changed += (_, e) => { if (!IsInsideGitDir(e.FullPath)) InvalidateCache(repoRoot); };
            _watcher.Created += (_, e) => { if (!IsInsideGitDir(e.FullPath)) InvalidateCache(repoRoot); };
            _watcher.Deleted += (_, e) => { if (!IsInsideGitDir(e.FullPath)) InvalidateCache(repoRoot); };
            _watcher.Renamed += (_, e) => { if (!IsInsideGitDir(e.FullPath)) InvalidateCache(repoRoot); };
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Failed to watch repo for {Repo}", repoRoot); }
    }

    internal static bool IsInsideGitDir(string fullPath) =>
        fullPath.Contains("/.git/", StringComparison.Ordinal)
        || fullPath.EndsWith("/.git", StringComparison.Ordinal)
        || (OperatingSystem.IsWindows() && (fullPath.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase)
            || fullPath.EndsWith(@"\.git", StringComparison.OrdinalIgnoreCase)));

    public void Dispose() { lock (_cacheSync) { _disposed = true; _watcher?.Dispose(); _cache.Clear(); } }
}
