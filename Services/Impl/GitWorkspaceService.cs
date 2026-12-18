using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Serialization;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Reads multi-repository state with one <c>git status --porcelain=v2 --branch</c> call per
/// repository and runs the small set of write operations exposed by the Git workspace.
/// Configured roots are persisted in application settings; the workspace never writes to
/// the user's repositories beyond the requested Git operation.
/// </summary>
public sealed class GitWorkspaceService : IGitWorkspaceService
{
    internal const string RepositoriesKey = "git_workspace_repositories";
    internal const string PinnedKey = "git_workspace_pinned";
    private const int RefreshConcurrency = 4;
    private const int MaxScanResults = 200;
    private const int MaxScanDepth = 8;
    private static readonly TimeSpan RefreshThrottle = TimeSpan.FromSeconds(15);
    private static readonly string[] ScanSkippedNames =
    [
        ".git", "node_modules", "bin", "obj", "Library", "DerivedData", ".build", ".gradle",
        ".idea", ".vs", "Pods", "Carthage", "vendor", "dist", "build", "target", "__pycache__"
    ];

    private readonly ISettingsService? _settings;
    private readonly IGitStatusService? _git;
    private readonly ILogger<GitWorkspaceService>? _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, GitRepositorySummary> _summaries = new(PlatformPath.Comparer);
    private readonly List<string> _roots = [];
    private readonly HashSet<string> _pinned = new(PlatformPath.Comparer);
    private readonly SemaphoreSlim _refreshGate = new(RefreshConcurrency, RefreshConcurrency);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _writeGates = new(PlatformPath.Comparer);
    private readonly Task _initialized;
    private bool _refreshStarted;

    public GitWorkspaceService(ISettingsService? settings, IGitStatusService? git, ILoggerFactory? loggerFactory = null)
    {
        _settings = settings;
        _git = git;
        _logger = loggerFactory?.CreateLogger<GitWorkspaceService>();
        _initialized = LoadConfigurationAsync();
    }

    public event Action? Changed;

    public IReadOnlyList<GitRepositorySummary> Repositories
    {
        get
        {
            lock (_sync)
            {
                return _roots.Select(root => _summaries.TryGetValue(root, out var summary)
                        ? summary with { IsPinned = _pinned.Contains(root) }
                        : GitRepositorySummary.Unavailable(root, false, false, null) with { IsPinned = _pinned.Contains(root) })
                    .OrderByDescending(summary => summary.IsPinned)
                    .ThenBy(summary => summary.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ToArray();
            }
        }
    }

    public IReadOnlyList<string> RepositoryRoots
    {
        get { lock (_sync) return _roots.ToArray(); }
    }

    public int DirtyRepositoryCount
    {
        get
        {
            lock (_sync)
                return _roots.Count(root => _summaries.TryGetValue(root, out var summary)
                    && summary.HasChanges && !summary.IsUnavailable);
        }
    }

    public string? GitVersion { get; private set; }
    public DateTimeOffset? LastRefreshed { get; private set; }
    public bool IsRefreshing => _refreshStarted;

    private async Task LoadConfigurationAsync()
    {
        try
        {
            var repositories = ReadList(RepositoriesKey);
            var pinned = ReadList(PinnedKey);
            lock (_sync)
            {
                foreach (var root in repositories.Where(Path.IsPathFullyQualified))
                    if (!_roots.Contains(root, PlatformPath.Comparer)) _roots.Add(root);
                foreach (var root in pinned) _pinned.Add(root);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to load Git workspace settings");
        }
    }

    private List<string> ReadList(string key)
    {
        var json = _settings?.Get(key);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.ListString) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void SaveConfiguration()
    {
        string repositories, pinned;
        lock (_sync)
        {
            repositories = JsonSerializer.Serialize(_roots, AppJsonContext.Default.ListString);
            pinned = JsonSerializer.Serialize(_pinned.ToList(), AppJsonContext.Default.ListString);
        }
        _settings?.SetDeferred(RepositoriesKey, repositories);
        _settings?.SetDeferred(PinnedKey, pinned);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (LastRefreshed == null && RepositoryRoots.Count > 0)
            await RefreshAllAsync(false, cancellationToken).ConfigureAwait(false);
    }

    public async Task RefreshAllAsync(bool force, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!force && LastRefreshed is { } last && DateTimeOffset.UtcNow - last < RefreshThrottle) return;
        if (Interlocked.Exchange(ref _refreshStarted, true)) return;
        try
        {
            var roots = RepositoryRoots;
            var results = new (string Root, GitRepositorySummary Summary)?[roots.Count];
            await Parallel.ForEachAsync(Enumerable.Range(0, roots.Count),
                new ParallelOptions { MaxDegreeOfParallelism = RefreshConcurrency, CancellationToken = cancellationToken },
                async (index, token) =>
                {
                    await _refreshGate.WaitAsync(token).ConfigureAwait(false);
                    try { results[index] = (roots[index], await ReadSummaryAsync(roots[index], token).ConfigureAwait(false)); }
                    finally { _refreshGate.Release(); }
                }).ConfigureAwait(false);
            lock (_sync)
            {
                foreach (var result in results)
                    if (result is { } value) _summaries[value.Root] = ApplyPinned(value.Summary);
            }
            await EnsureGitVersionAsync().ConfigureAwait(false);
            LastRefreshed = DateTimeOffset.Now;
            Changed?.Invoke();
        }
        finally
        {
            Interlocked.Exchange(ref _refreshStarted, false);
        }
    }

    public async Task<GitRepositorySummary?> RefreshAsync(string root, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!IsConfigured(root)) return null;
        var summary = await ReadSummaryAsync(root, cancellationToken).ConfigureAwait(false);
        lock (_sync) _summaries[root] = ApplyPinned(summary);
        await EnsureGitVersionAsync().ConfigureAwait(false);
        LastRefreshed = DateTimeOffset.Now;
        Changed?.Invoke();
        return summary;
    }

    public async Task<GitRepositorySummary?> GetRepositoryAsync(string root, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
            if (_summaries.TryGetValue(root, out var summary)) return ApplyPinned(summary);
        return await RefreshAsync(root, cancellationToken).ConfigureAwait(false);
    }

    private GitRepositorySummary ApplyPinned(GitRepositorySummary summary) => summary with
    {
        IsPinned = IsPinned(summary.Root)
    };

    private bool IsPinned(string root)
    {
        lock (_sync) return _pinned.Contains(root);
    }

    private bool IsConfigured(string root)
    {
        lock (_sync) return _roots.Contains(root, PlatformPath.Comparer);
    }

    public async Task AddRepositoriesAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        var added = new List<string>();
        foreach (var candidate in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = await Task.Run(() => ResolveRepositoryRoot(candidate), cancellationToken).ConfigureAwait(false);
            if (root == null) continue;
            lock (_sync)
            {
                if (_roots.Contains(root, PlatformPath.Comparer)) continue;
                _roots.Add(root);
                added.Add(root);
            }
        }
        if (added.Count == 0) return;
        SaveConfiguration();
        foreach (var root in added)
        {
            var summary = await ReadSummaryAsync(root, cancellationToken).ConfigureAwait(false);
            lock (_sync) _summaries[root] = ApplyPinned(summary);
        }
        await EnsureGitVersionAsync().ConfigureAwait(false);
        LastRefreshed = DateTimeOffset.Now;
        Changed?.Invoke();
    }

    public async Task RemoveRepositoryAsync(string root, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            if (!_roots.Remove(root)) return;
            _summaries.Remove(root);
            _pinned.Remove(root);
        }
        SaveConfiguration();
        Changed?.Invoke();
    }

    public async Task RelocateRepositoryAsync(string oldRoot, string newRoot, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        var resolved = await Task.Run(() => ResolveRepositoryRoot(newRoot), cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(LocalizationText.Get("git.no-repository"));
        bool pinned;
        lock (_sync)
        {
            var index = _roots.FindIndex(item => PlatformPath.PathsEqual(item, oldRoot));
            if (index < 0) return;
            pinned = _pinned.Remove(oldRoot);
            _summaries.Remove(oldRoot);
            if (_roots.Contains(resolved, PlatformPath.Comparer))
            {
                _roots.RemoveAt(index);
            }
            else
            {
                _roots[index] = resolved;
            }
            if (pinned) _pinned.Add(resolved);
        }
        SaveConfiguration();
        var summary = await ReadSummaryAsync(resolved, cancellationToken).ConfigureAwait(false);
        lock (_sync) _summaries[resolved] = ApplyPinned(summary);
        await EnsureGitVersionAsync().ConfigureAwait(false);
        LastRefreshed = DateTimeOffset.Now;
        Changed?.Invoke();
    }

    public Task<IReadOnlyList<GitRepositoryScanItem>> DiscoverPinnedAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<GitRepositoryScanItem>>(() =>
        {
            var configured = RepositoryRoots.ToHashSet(PlatformPath.Comparer);
            var seen = new HashSet<string>(PlatformPath.Comparer);
            var results = new List<GitRepositoryScanItem>();
            foreach (var folder in folderPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
                var root = ResolveRepositoryRoot(folder);
                if (root == null || configured.Contains(root) || !seen.Add(root)) continue;
                results.Add(new GitRepositoryScanItem(root, GitRepositorySummary.RepositoryName(root), TryReadBranch(root)));
            }
            return results.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, cancellationToken);

    public async Task SetPinnedAsync(string root, bool pinned, CancellationToken cancellationToken = default)
    {
        await _initialized.WaitAsync(cancellationToken).ConfigureAwait(false);
        lock (_sync)
        {
            if (!_roots.Contains(root, PlatformPath.Comparer)) return;
            if (pinned) _pinned.Add(root); else _pinned.Remove(root);
        }
        SaveConfiguration();
        Changed?.Invoke();
    }

    internal static string? ResolveRepositoryRoot(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var full = Path.GetFullPath(path);
            if (File.Exists(full)) full = Path.GetDirectoryName(full) ?? full;
            var current = full;
            while (true)
            {
                var git = Path.Combine(current, ".git");
                if (Directory.Exists(git) || File.Exists(git)) return current;
                var parent = Path.GetDirectoryName(current);
                if (parent == null || parent == current) return null;
                current = parent;
            }
        }
        catch { return null; }
    }

    public Task<IReadOnlyList<GitRepositoryScanItem>> ScanAsync(string root, int maxDepth, CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<GitRepositoryScanItem>>(() => ScanCore(root, maxDepth, cancellationToken), cancellationToken);

    private IReadOnlyList<GitRepositoryScanItem> ScanCore(string root, int maxDepth, CancellationToken token)
    {
        var results = new List<GitRepositoryScanItem>();
        if (!Directory.Exists(root)) return results;
        var depthLimit = Math.Clamp(maxDepth, 0, MaxScanDepth);
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((Path.GetFullPath(root), 0));
        var configured = RepositoryRoots.ToHashSet(PlatformPath.Comparer);
        while (queue.Count > 0 && results.Count < MaxScanResults)
        {
            token.ThrowIfCancellationRequested();
            var (directory, depth) = queue.Dequeue();
            if (HasGitMarker(directory))
            {
                if (!configured.Contains(directory))
                    results.Add(new GitRepositoryScanItem(directory, GitRepositorySummary.RepositoryName(directory), TryReadBranch(directory)));
                continue;
            }
            if (depth >= depthLimit) continue;
            IEnumerable<string> children;
            try { children = Directory.EnumerateDirectories(directory); }
            catch (Exception) { continue; }
            foreach (var child in children)
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(child);
                if (ScanSkippedNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    if (new DirectoryInfo(child).LinkTarget != null) continue;
                }
                catch { continue; }
                queue.Enqueue((child, depth + 1));
            }
        }
        return results.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static bool HasGitMarker(string directory)
    {
        try
        {
            var git = Path.Combine(directory, ".git");
            return Directory.Exists(git) || File.Exists(git);
        }
        catch { return false; }
    }

    internal static string? TryReadHeadOid(string root)
    {
        try
        {
            var gitDirectory = ResolveGitDirectory(root);
            if (gitDirectory == null) return null;
            var head = Path.Combine(gitDirectory, "HEAD");
            if (!File.Exists(head)) return null;
            var content = File.ReadAllText(head).Trim();
            const string refPrefix = "ref: ";
            if (!content.StartsWith(refPrefix, StringComparison.Ordinal)) return content;
            var relRef = content[refPrefix.Length..].Trim();
            var refFile = Path.Combine(gitDirectory, relRef.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(refFile)) return File.ReadAllText(refFile).Trim();
            var packed = Path.Combine(gitDirectory, "packed-refs");
            if (File.Exists(packed))
            {
                foreach (var line in File.ReadLines(packed))
                {
                    if (line.Length == 0 || line[0] is '#' or '^') continue;
                    var sep = line.IndexOf(' ');
                    if (sep > 0 && string.Equals(line[(sep + 1)..].Trim(), relRef, StringComparison.Ordinal))
                        return line[..sep];
                }
            }
            return content;
        }
        catch { return null; }
    }

    private static string? ResolveGitDirectory(string root)
    {
        var gitPath = Path.Combine(root, ".git");
        if (Directory.Exists(gitPath)) return gitPath;
        if (!File.Exists(gitPath)) return null;
        var first = File.ReadLines(gitPath).FirstOrDefault(line => line.StartsWith("gitdir:", StringComparison.Ordinal));
        if (first == null) return null;
        var target = first["gitdir:".Length..].Trim();
        return Path.IsPathFullyQualified(target) ? target : Path.GetFullPath(Path.Combine(root, target));
    }

    internal static string? TryReadBranch(string root)
    {
        try
        {
            var gitDirectory = ResolveGitDirectory(root);
            if (gitDirectory == null) return null;
            var head = Path.Combine(gitDirectory, "HEAD");
            if (!File.Exists(head)) return null;
            var content = File.ReadAllText(head).Trim();
            const string prefix = "ref: refs/heads/";
            if (content.StartsWith(prefix, StringComparison.Ordinal)) return content[prefix.Length..];
            return content.Length >= 7 ? content[..7] : content;
        }
        catch { return null; }
    }

    private async Task<GitRepositorySummary> ReadSummaryAsync(string root, CancellationToken token)
    {
        var pinned = IsPinned(root);
        if (!Directory.Exists(root))
            return GitRepositorySummary.Unavailable(root, true, false, LocalizationText.Get("gitw.path-missing")) with { IsPinned = pinned };
        if (DistributionChannel.IsAppStore && !DirectoryAccess.Current.CanAccess(root))
            return GitRepositorySummary.Unavailable(root, false, true, LocalizationText.Get("gitw.need-access")) with { IsPinned = pinned };
        try
        {
            var output = await RunGitAsync(root, "workspace-status", [], token, allowExitOne: false).ConfigureAwait(false);
            var parsed = ParseSummary(root, output);
            return parsed with { IsPinned = pinned, LastUpdated = DateTimeOffset.Now };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Git workspace status failed for {Root}", root);
            lock (_sync)
                if (_summaries.TryGetValue(root, out var previous))
                    return previous with { Error = ex.Message, LastUpdated = DateTimeOffset.Now, IsPinned = pinned };
            return GitRepositorySummary.Unavailable(root, false, false, ex.Message) with { IsPinned = pinned };
        }
    }

    internal static GitRepositorySummary ParseSummary(string root, string output)
    {
        var branch = string.Empty;
        var ahead = 0;
        var behind = 0;
        var hasRemote = false;
        var changes = new List<GitPathState>();
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length == 0) continue;
            if (token.StartsWith("# branch.head ", StringComparison.Ordinal))
            {
                branch = token["# branch.head ".Length..].Trim();
                if (branch == "(detached)") branch = LocalizationText.Get("gitw.detached");
                continue;
            }
            if (token.StartsWith("# branch.ab ", StringComparison.Ordinal))
            {
                var parts = token["# branch.ab ".Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                foreach (var part in parts)
                {
                    if (part.Length < 2) continue;
                    if (part[0] == '+' && int.TryParse(part[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var a)) ahead = a;
                    else if (part[0] == '-' && int.TryParse(part[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var b)) behind = b;
                }
                continue;
            }
            if (token.StartsWith("# branch.upstream ", StringComparison.Ordinal))
            {
                hasRemote = true;
                continue;
            }
            if (token.StartsWith("# ", StringComparison.Ordinal)) continue;
            if (token[0] == '1')
            {
                var fields = token.Split(' ', 9);
                if (fields.Length < 9 || fields[1].Length < 2) continue;
                changes.Add(new GitPathState(fields[8], StatusCode(fields[1][0]), StatusCode(fields[1][1])));
            }
            else if (token[0] == '2')
            {
                var fields = token.Split(' ', 10);
                if (fields.Length < 10 || fields[1].Length < 2) continue;
                string? original = i + 1 < tokens.Length ? tokens[++i] : null;
                changes.Add(new GitPathState(fields[9], StatusCode(fields[1][0]), StatusCode(fields[1][1]), original));
            }
            else if (token[0] == 'u')
            {
                var fields = token.Split(' ', 11);
                if (fields.Length < 11 || fields[1].Length < 2) continue;
                changes.Add(new GitPathState(fields[10], StatusCode(fields[1][0]), StatusCode(fields[1][1])));
            }
            else if (token[0] == '?')
            {
                var path = token.Length > 2 ? token[2..] : string.Empty;
                if (path.Length > 0) changes.Add(new GitPathState(path, '?', '?'));
            }
        }
        return new GitRepositorySummary(root, GitRepositorySummary.RepositoryName(root), branch, ahead, behind,
            changes, hasRemote, false, false, null, DateTimeOffset.Now, false);
    }

    // Porcelain v2 writes an unmodified side as '.'; the shared model uses the v1 space.
    private static char StatusCode(char code) => code == '.' ? ' ' : code;

    public async Task ApplyAsync(string root, IReadOnlyList<string> relativePaths, GitMutation mutation, CancellationToken cancellationToken = default)
    {
        if (_git == null) throw new IOException(LocalizationText.Get("git.unavailable"));
        var absolute = relativePaths.Count == 0
            ? [root]
            : relativePaths.Select(path => Path.GetFullPath(Path.Combine(root, path))).ToArray();
        var context = await _git.GetContextAsync(absolute, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(LocalizationText.Get("git.invalid-scope"));
        await _git.ApplyAsync(context, mutation, cancellationToken).ConfigureAwait(false);
        await RefreshAsync(root, cancellationToken).ConfigureAwait(false);
    }

    public async Task CommitAsync(string root, string message, bool stageAll, CancellationToken cancellationToken = default)
    {
        var trimmed = message.Trim();
        if (trimmed.Length == 0) throw new IOException(LocalizationText.Get("gitw.message-required"));
        if (trimmed.Length > 10000) throw new IOException(LocalizationText.Get("gitw.message-too-long"));
        var summary = await GetRepositoryAsync(root, cancellationToken).ConfigureAwait(false);
        if (summary is { HasConflicts: true }) throw new IOException(LocalizationText.Get("git.conflicts"));
        if (summary is { IsUnavailable: true }) throw new IOException(summary.Error ?? LocalizationText.Get("gitw.path-missing"));
        if (summary is not { StagedCount: > 0 })
        {
            if (!stageAll) throw new IOException(LocalizationText.Get("gitw.nothing-staged"));
            await RunGitAsync(root, "stage-all", [], cancellationToken, write: true).ConfigureAwait(false);
        }
        await WithWriteLockAsync(root, () => RunGitAsync(root, "commit", [trimmed], cancellationToken, write: true), cancellationToken).ConfigureAwait(false);
        await RefreshAsync(root, cancellationToken).ConfigureAwait(false);
    }

    public async Task PullAsync(string root, CancellationToken cancellationToken = default)
    {
        var summary = await GetRepositoryAsync(root, cancellationToken).ConfigureAwait(false);
        if (summary is { HasConflicts: true }) throw new IOException(LocalizationText.Get("git.conflicts"));
        if (summary is { HasRemote: false }) throw new IOException(LocalizationText.Get("gitw.no-remote"));
        await WithWriteLockAsync(root, () => RunGitAsync(root, "pull", [], cancellationToken, write: true), cancellationToken).ConfigureAwait(false);
        await RefreshAsync(root, cancellationToken).ConfigureAwait(false);
    }

    public async Task PushAsync(string root, CancellationToken cancellationToken = default)
    {
        var summary = await GetRepositoryAsync(root, cancellationToken).ConfigureAwait(false);
        if (summary is { HasRemote: false }) throw new IOException(LocalizationText.Get("gitw.no-remote"));
        if (summary is { Ahead: 0 }) throw new IOException(LocalizationText.Get("gitw.nothing-to-push"));
        await WithWriteLockAsync(root, () => RunGitAsync(root, "push", [], cancellationToken, write: true), cancellationToken).ConfigureAwait(false);
        await RefreshAsync(root, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureGitVersionAsync()
    {
        if (GitVersion == null) GitVersion = await GitStatusService.CheckAvailabilityAsync().ConfigureAwait(false);
    }

    public async Task<GitPullAllResult> PullAllAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        var candidates = Repositories.Where(repo => !repo.IsUnavailable && !repo.HasConflicts && repo.HasRemote).ToArray();
        var updated = 0;
        var unchanged = 0;
        var failed = 0;
        await Parallel.ForEachAsync(candidates,
            new ParallelOptions { MaxDegreeOfParallelism = RefreshConcurrency, CancellationToken = cancellationToken },
            async (repo, token) =>
            {
                try
                {
                    var beforeHead = TryReadHeadOid(repo.Root);
                    var output = await RunGitAsync(repo.Root, "pull", [], token, write: true).ConfigureAwait(false);
                    var afterHead = TryReadHeadOid(repo.Root);
                    var changed = beforeHead != null && afterHead != null
                        ? !string.Equals(beforeHead, afterHead, StringComparison.Ordinal)
                        : !output.Contains("Already up to date", StringComparison.OrdinalIgnoreCase)
                          && !output.Contains("Already up-to-date", StringComparison.OrdinalIgnoreCase);
                    if (changed) Interlocked.Increment(ref updated);
                    else Interlocked.Increment(ref unchanged);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "Pull all failed for {Root}", repo.Root);
                    Interlocked.Increment(ref failed);
                }
            }).ConfigureAwait(false);
        await RefreshAllAsync(true, cancellationToken).ConfigureAwait(false);
        return new GitPullAllResult(updated, unchanged, failed);
    }

    private async Task WithWriteLockAsync(string root, Func<Task> action, CancellationToken token)
    {
        var gate = _writeGates.GetOrAdd(root, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public async Task<string> GetDiffAsync(string root, string relativePath, bool staged, CancellationToken cancellationToken = default)
    {
        if (_git == null) throw new IOException(LocalizationText.Get("git.unavailable"));
        if (!GitStatusService.IsRepositoryPath(relativePath))
            throw new IOException(LocalizationText.Get("git.invalid-scope"));
        var summary = await GetRepositoryAsync(root, cancellationToken).ConfigureAwait(false);
        var state = summary?.Changes.FirstOrDefault(change => change.Path == relativePath);
        if (!staged && state?.IsUntracked == true)
        {
            try { return await RunGitAsync(root, "untracked-diff", [relativePath], cancellationToken, allowExitOne: true).ConfigureAwait(false); }
            catch (IOException) { return string.Empty; }
        }
        var absolute = Path.Combine(root, relativePath);
        return await _git.GetDiffAsync(absolute, staged, cancellationToken).ConfigureAwait(false);
    }

    public async Task<GitHistoryPage> GetHistoryAsync(string root, string? relativePath, int skip, CancellationToken cancellationToken = default)
    {
        if (_git == null) throw new IOException(LocalizationText.Get("git.unavailable"));
        var scope = relativePath == null ? root : Path.Combine(root, relativePath);
        var context = await _git.GetContextAsync([scope], cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(LocalizationText.Get("git.no-repository"));
        return await _git.GetHistoryAsync(context, skip, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string root, string commitId, CancellationToken cancellationToken = default)
    {
        if (!GitStatusService.IsObjectId(commitId)) throw new ArgumentException(nameof(commitId));
        var output = await RunGitAsync(root, "commit-files", [commitId], cancellationToken).ConfigureAwait(false);
        return ParseCommitFiles(output);
    }

    internal static IReadOnlyList<GitCommitFile> ParseCommitFiles(string output)
    {
        var tokens = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<GitCommitFile>();
        for (var i = 0; i < tokens.Length; i++)
        {
            var status = tokens[i].TrimStart('\n', '\r');
            if (status.Length == 0) continue;
            var code = status[0];
            if (code is not ('M' or 'A' or 'D' or 'R' or 'C' or 'T' or 'U')) continue;
            if (i + 1 >= tokens.Length) break;
            var path = tokens[++i];
            string? original = null;
            if (code is 'R' or 'C' && i + 1 < tokens.Length) original = tokens[++i];
            files.Add(new GitCommitFile(path, code, original));
        }
        return files;
    }

    public async Task<string> GetCommitDiffAsync(string root, string commitId, string? relativePath, CancellationToken cancellationToken = default)
    {
        if (_git == null) throw new IOException(LocalizationText.Get("git.unavailable"));
        if (!GitStatusService.IsObjectId(commitId)) throw new ArgumentException(nameof(commitId));
        var context = await _git.GetContextAsync([root], cancellationToken).ConfigureAwait(false)
            ?? throw new IOException(LocalizationText.Get("git.no-repository"));
        var paths = relativePath == null ? new[] { "." } : new[] { relativePath };
        if (paths.Any(path => !GitStatusService.IsRepositoryPath(path))) throw new ArgumentException(nameof(relativePath));
        var commit = new GitCommit(commitId, string.Empty, string.Empty, DateTimeOffset.Now, string.Empty, paths);
        return await _git.GetCommitDiffAsync(context, commit, cancellationToken).ConfigureAwait(false);
    }

    private async Task<string> RunGitAsync(string root, string operation, IReadOnlyList<string> args, CancellationToken token,
        bool write = false, bool allowExitOne = false)
    {
        DirectoryAccess.Current.EnsureAccess(root);
        DirectoryAccess.Current.EnsureAccess(Path.Combine(root, ".git"));
        var executable = DistributionChannel.IsAppStore ? GitStatusService.CurrentStoreGitPath : GitStatusService.ResolveSystemGit();
        if (executable == null) throw new IOException(LocalizationText.Get("git.unavailable"));
        var start = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (DistributionChannel.IsAppStore)
        {
            start.FileName = Path.Combine(RuntimePaths.BundleExecutableDirectory, "MacExplorer.Git");
            start.ArgumentList.Add(executable);
            start.ArgumentList.Add(root);
            start.ArgumentList.Add(operation);
            foreach (var arg in args) start.ArgumentList.Add(arg);
            DirectoryAccess.Current.ConfigureHelper(start, root, Path.Combine(root, ".git"));
        }
        else
        {
            start.FileName = executable;
            start.WorkingDirectory = root;
            foreach (var arg in GitPrefixArguments(operation)) start.ArgumentList.Add(arg);
            foreach (var arg in OperationArguments(operation, args)) start.ArgumentList.Add(arg);
        }
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.Ordinal)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(write ? 120 : 15));
        using var process = Process.Start(start) ?? throw new IOException(LocalizationText.Get("git.unavailable"));
        try
        {
            var outputTask = ReadBoundedTextAsync(process.StandardOutput, token);
            var errorTask = ReadBoundedTextAsync(process.StandardError, token);
            await Task.WhenAll(outputTask, process.WaitForExitAsync(timeout.Token)).WaitAsync(timeout.Token).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0 && !(allowExitOne && process.ExitCode == 1))
                throw new IOException(error.Trim().Length > 0 ? error.Trim() : LocalizationText.Get("gitw.command-failed", operation));
            return await outputTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException(LocalizationText.Get("git.timeout"));
        }
        finally
        {
            if (!process.HasExited) process.Kill(true);
        }
    }

    private static IEnumerable<string> GitPrefixArguments(string operation)
    {
        yield return "--no-pager";
        yield return "--no-optional-locks";
        if (operation != "check-ignore") yield return "--literal-pathspecs";
        yield return "-c";
        yield return "core.fsmonitor=false";
        yield return "-c";
        yield return $"core.hooksPath={GitStatusService.NullDevicePath}";
        yield return "-c";
        yield return "core.quotepath=false";
    }

    internal static string[] OperationArguments(string operation, IReadOnlyList<string> args) => operation switch
    {
        "workspace-status" when args.Count == 0 => ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignore-submodules=dirty"],
        "stage-all" when args.Count == 0 => ["add", "--all"],
        "commit" when args.Count == 1 => ["commit", "--no-verify", "-m", args[0]],
        "pull" when args.Count == 0 => ["pull", "--ff-only"],
        "push" when args.Count == 0 => ["push"],
        "commit-files" when args.Count == 1 => ["show", "--format=", "--name-status", "-z", "--find-renames", "--first-parent", args[0]],
        "untracked-diff" when args.Count == 1 => ["diff", "--no-index", "--no-color", "--", GitStatusService.NullDevicePath, args[0]],
        _ => throw new ArgumentException(nameof(operation))
    };

    private static async Task<string> ReadBoundedTextAsync(StreamReader reader, CancellationToken token)
    {
        var text = new StringBuilder();
        var buffer = new char[8192];
        int count;
        while ((count = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (text.Length + count > 8 * 1024 * 1024)
                throw new IOException(LocalizationText.Get("git.output-too-large"));
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }
}
