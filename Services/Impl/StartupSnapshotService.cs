using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Serialization;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Persists a tiny atomic JSON snapshot under CacheDirectory so repeat cold launches paint Home and
/// sidebar state on frame 1 without waiting for disk/DB reconciliation. Never throws or blocks startup.
/// </summary>
internal sealed class StartupSnapshotService : IDisposable
{
    private const string SnapshotFileName = "startup_snapshot_v1.json";
    private const long MaxSnapshotBytes = 256 * 1024;
    private static readonly TimeSpan SaveDebounce = TimeSpan.FromMilliseconds(450);

    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly object _writeGate = new();
    private StartupSnapshot? _current;
    private bool _loaded;
    private bool _dirty;
    private bool _disposed;
    private CancellationTokenSource? _saveCts;
    private Task? _preloadTask;

    public StartupSnapshotService(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(RuntimePaths.CacheDirectory, SnapshotFileName);
    }

    public string FilePath => _filePath;

    /// <summary>Starts reading and deserializing the snapshot on a background thread during early startup.</summary>
    public void PreloadInBackground()
    {
        lock (_gate)
        {
            if (_loaded || _preloadTask != null || _disposed)
                return;
            _preloadTask = Task.Run(() =>
            {
                var loaded = LoadFromDisk();
                lock (_gate)
                {
                    if (!_loaded)
                    {
                        _current = loaded;
                        _loaded = true;
                    }
                    _preloadTask = null;
                }
            });
        }
    }

    /// <summary>Loads the snapshot once lazily on first read. Returns null if missing, corrupt, or outdated.</summary>
    public StartupSnapshot? GetSnapshot()
    {
        Task? pending;
        lock (_gate)
        {
            if (_loaded)
                return _current;
            pending = _preloadTask;
        }

        // Wait briefly for an in-flight preload instead of reading the file twice.
        if (pending != null)
        {
            try { pending.Wait(TimeSpan.FromMilliseconds(50)); } catch { }
            lock (_gate)
            {
                if (_loaded)
                    return _current;
            }
        }

        var loaded = LoadFromDisk();
        lock (_gate)
        {
            if (!_loaded)
            {
                _loaded = true;
                _current = loaded;
            }
            return _current;
        }
    }

    public void Update(Func<StartupSnapshot, StartupSnapshot> updater)
    {
        ArgumentNullException.ThrowIfNull(updater);
        CancellationTokenSource? ctsToStart = null;
        CancellationToken token;
        lock (_gate)
        {
            if (_disposed) return;
            if (!_loaded)
            {
                _loaded = true;
                _current = LoadFromDisk();
            }
            var baseline = _current ?? new StartupSnapshot();
            var next = updater(baseline) with
            {
                Version = StartupSnapshot.CurrentVersion,
                SavedUtc = DateTime.UtcNow
            };
            _current = next;
            _dirty = true;

            _saveCts?.Cancel();
            _saveCts?.Dispose();
            ctsToStart = new CancellationTokenSource();
            _saveCts = ctsToStart;
            token = ctsToStart.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(SaveDebounce, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;
                FlushNow();
            }
            catch (OperationCanceledException) { }
            catch { }
        }, token);
    }

    public void FlushNow()
    {
        StartupSnapshot? toWrite;
        lock (_gate)
        {
            if (!_dirty || _current == null) return;
            toWrite = _current;
            _dirty = false;
        }

        WriteToDisk(toWrite);
    }

    private StartupSnapshot? LoadFromDisk()
    {
        try
        {
            var info = new FileInfo(_filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxSnapshotBytes)
                return null;

            using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var snapshot = JsonSerializer.Deserialize(stream, AppJsonContext.Default.StartupSnapshot);
            return snapshot is { Version: StartupSnapshot.CurrentVersion } ? SanitizeSnapshot(snapshot) : null;
        }
        catch
        {
            return null;
        }
    }

    private static StartupSnapshot SanitizeSnapshot(StartupSnapshot snapshot)
        => snapshot with
        {
            LocalVolumes = snapshot.LocalVolumes?.Where(v => v != null).ToArray() ?? [],
            ExternalVolumes = snapshot.ExternalVolumes?.Where(v => v != null).ToArray() ?? [],
            Disks = snapshot.Disks?.Where(d => d != null).ToArray() ?? [],
            PinnedFolders = snapshot.PinnedFolders?.Where(f => f != null).ToArray() ?? [],
            PinnedGroups = snapshot.PinnedGroups?.Where(g => g != null).ToArray() ?? [],
            SidebarTags = snapshot.SidebarTags?.Where(t => t != null).ToArray() ?? [],
            HomePreferences = snapshot.HomePreferences ?? new HomeSectionPreferences(),
            Presets = snapshot.Presets?.Where(p => p != null).ToArray() ?? [],
            FrequentFolders = snapshot.FrequentFolders?.Where(f => f?.Entry != null).ToArray() ?? [],
            InboxItems = snapshot.InboxItems?.Where(i => i?.Entry != null).ToArray() ?? [],
            CollectionTags = snapshot.CollectionTags?.Where(t => t != null).ToArray() ?? [],
            CollectionMemberships = snapshot.CollectionMemberships?.Where(m => m != null).ToArray() ?? [],
            CollectionEntries = snapshot.CollectionEntries?.Where(e => e != null).ToArray() ?? []
        };

    private void WriteToDisk(StartupSnapshot snapshot)
    {
        lock (_writeGate)
        {
            string? tempPath = null;
            try
            {
                var directory = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                var utf8 = JsonSerializer.SerializeToUtf8Bytes(snapshot, AppJsonContext.Default.StartupSnapshot);
                if (utf8.Length > MaxSnapshotBytes)
                    return;

                tempPath = $"{_filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tempPath, utf8);
                File.Move(tempPath, _filePath, overwrite: true);
                tempPath = null;
            }
            catch
            {
                // Snapshot caching is best-effort only.
            }
            finally
            {
                if (tempPath != null)
                {
                    try { File.Delete(tempPath); } catch { }
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _saveCts?.Cancel();
            _saveCts?.Dispose();
            _saveCts = null;
        }
        FlushNow();
    }
}
