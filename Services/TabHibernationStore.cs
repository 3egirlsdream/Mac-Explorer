using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using MacExplorer.Serialization;

namespace MacExplorer.Services;

/// <summary>Persists idle tab hibernation snapshots to local cache storage and cleans up closed/orphaned files.</summary>
internal sealed class TabHibernationStore
{
    internal static readonly TimeSpan DefaultLegacyOrphanMaxAge = TimeSpan.FromHours(24);
    private readonly ConcurrentDictionary<string, byte> _activeWindowSessions = new(StringComparer.Ordinal);

    internal static TabHibernationStore Default { get; } = new(ResolveDefaultRootDirectory());

    private readonly string _rootDirectory;
    private readonly Func<int, bool> _isProcessAlive;
    private readonly Func<DateTime> _utcNow;
    private readonly TimeSpan _legacyOrphanMaxAge;

    internal TabHibernationStore(
        string rootDirectory,
        Func<int, bool>? isProcessAlive = null,
        Func<DateTime>? utcNow = null,
        TimeSpan? legacyOrphanMaxAge = null)
    {
        _rootDirectory = rootDirectory;
        _isProcessAlive = isProcessAlive ?? DefaultIsProcessAlive;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _legacyOrphanMaxAge = legacyOrphanMaxAge ?? DefaultLegacyOrphanMaxAge;
    }

    internal string RootDirectory => _rootDirectory;
    internal Func<TabHibernationSnapshot, CancellationToken, Task>? AfterWriteAsync { get; set; }

    internal static string CreateWindowSessionId()
        => $"p{Environment.ProcessId}-{Guid.NewGuid():N}";

    internal static bool TryParseProcessId(string sessionId, out int pid)
    {
        pid = 0;
        if (string.IsNullOrEmpty(sessionId) || sessionId[0] != 'p')
            return false;
        var dash = sessionId.IndexOf('-', 1);
        if (dash <= 1 || dash >= sessionId.Length - 1)
            return false;
        return int.TryParse(sessionId.AsSpan(1, dash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0;
    }

    internal static string ResolveDefaultRootDirectory()
    {
        string baseDir;
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            baseDir = Path.Combine(home, "Library", "Caches", "MacExplorer");
        }
        else
        {
            baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MacExplorer",
                "Cache");
        }
        return Path.Combine(baseDir, "tab-hibernation");
    }

    internal void RegisterWindowSession(string windowSessionId)
        => _activeWindowSessions.TryAdd(ValidateSessionId(windowSessionId), 0);

    private string ResolveWindowDirectory(string windowSessionId)
        => Path.Combine(_rootDirectory, ValidateSessionId(windowSessionId));

    private static string ValidateSessionId(string windowSessionId)
    {
        if (string.IsNullOrWhiteSpace(windowSessionId)
            || windowSessionId.Contains("..", StringComparison.Ordinal)
            || windowSessionId.IndexOfAny(['/', '\\']) >= 0
            || Path.IsPathRooted(windowSessionId))
        {
            throw new ArgumentException("Invalid hibernation window session ID.", nameof(windowSessionId));
        }
        return windowSessionId;
    }

    internal string GetSnapshotPath(string windowSessionId, Guid tabId)
        => Path.Combine(ResolveWindowDirectory(windowSessionId), $"{tabId:N}.json");

    internal async Task<string?> WriteAsync(string windowSessionId, TabHibernationSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        try
        {
            var windowDir = ResolveWindowDirectory(windowSessionId);
            var targetPath = Path.Combine(windowDir, $"{snapshot.TabId:N}.json");
            var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await Task.Run(async () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(windowDir);
                    var json = JsonSerializer.Serialize(snapshot, AppJsonContext.Default.TabHibernationSnapshot);
                    await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
                    File.Move(tempPath, targetPath, overwrite: true);
                }, cancellationToken).ConfigureAwait(false);
                if (AfterWriteAsync != null)
                    await AfterWriteAsync(snapshot, cancellationToken).ConfigureAwait(false);
                return targetPath;
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch
            {
                TryDeleteFile(tempPath);
                return null;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal async Task<TabHibernationSnapshot?> ReadAsync(string windowSessionId, Guid tabId, CancellationToken cancellationToken = default)
    {
        var path = GetSnapshotPath(windowSessionId, tabId);
        if (!File.Exists(path)) return null;
        try
        {
            return await Task.Run(async () =>
            {
                var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
                var snapshot = JsonSerializer.Deserialize(json, AppJsonContext.Default.TabHibernationSnapshot);
                return snapshot is { Version: TabHibernationSnapshot.CurrentVersion } ? snapshot : null;
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    internal void Delete(string windowSessionId, Guid tabId)
    {
        var path = GetSnapshotPath(windowSessionId, tabId);
        TryDeleteFile(path);
        TryDeleteFile(path + ".tmp");
    }

    internal void DeleteWindow(string windowSessionId)
    {
        var validated = ValidateSessionId(windowSessionId);
        _activeWindowSessions.TryRemove(validated, out _);
        var windowDir = Path.Combine(_rootDirectory, validated);
        try
        {
            if (Directory.Exists(windowDir))
                Directory.Delete(windowDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of local cache directory.
        }
    }

    internal void CleanupOrphanedSessions(IEnumerable<string>? activeSessionIds = null)
    {
        if (!Directory.Exists(_rootDirectory)) return;
        var active = activeSessionIds != null
            ? new HashSet<string>(activeSessionIds, StringComparer.Ordinal)
            : new HashSet<string>(_activeWindowSessions.Keys, StringComparer.Ordinal);
        var legacyCutoff = _utcNow() - _legacyOrphanMaxAge;
        var currentPid = Environment.ProcessId;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(_rootDirectory))
            {
                var name = Path.GetFileName(dir);
                if (active.Contains(name)) continue;
                if (TryParseProcessId(name, out var pid))
                {
                    // Same-PID unregistered directories are orphans from closed windows or prior crashes
                    // that happened to reuse this PID; other-PID directories are kept while alive
                    // unless they are older than the max-age bound (guarding against PID reuse).
                    if (pid != currentPid && _isProcessAlive(pid) && GetDirectoryLastActivityUtc(dir) > legacyCutoff)
                        continue;
                }
                else if (GetDirectoryLastActivityUtc(dir) > legacyCutoff)
                {
                    continue;
                }
                try { Directory.Delete(dir, recursive: true); }
                catch { }
            }
        }
        catch
        {
            // Ignore cache directory enumeration failures.
        }
    }

    private static DateTime GetDirectoryLastActivityUtc(string directoryPath)
    {
        var latest = Directory.GetLastWriteTimeUtc(directoryPath);
        try
        {
            foreach (var file in Directory.EnumerateFiles(directoryPath))
            {
                var fileWrite = File.GetLastWriteTimeUtc(file);
                if (fileWrite > latest) latest = fileWrite;
            }
        }
        catch { }
        return latest;
    }

    private static bool DefaultIsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        if (pid == Environment.ProcessId) return true;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }
}
