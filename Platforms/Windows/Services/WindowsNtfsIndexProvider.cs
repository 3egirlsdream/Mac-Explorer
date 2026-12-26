using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using Microsoft.Win32.SafeHandles;
using MacExplorer.Services;
using System.Runtime.InteropServices;
using System.Security.Principal;
using MacExplorer.Platforms.Shared;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services.Search;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Tier-2 Windows NTFS MFT + USN provider.
/// Prefers the stateless read-only MExplorer.IndexService helper (one-time UAC, zero UAC afterward,
/// keeps main GUI standard-user so drag-and-drop continues working). Falls back to direct volume read
/// if the user explicitly launched MExplorer elevated. Never falls back to 8-thread HDD directory walks.
/// </summary>
public sealed class WindowsNtfsIndexProvider : INtfsIndexProvider, IDisposable
{
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint ERROR_SERVICE_DOES_NOT_EXIST = 1060;
    private const uint ERROR_ACCESS_DENIED = 5;
    private const int SC_STATUS_PROCESS_INFO = 0;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenUserClass = 1;
    private const int GetFileExInfoStandard = 0;
    private const ulong FrnMask48 = 0x0000_FFFF_FFFF_FFFFUL;
    private const int MaxUsnCatchUpPages = 8;
    private const long MaxUsnCatchUpBytes = 2L * 1024 * 1024;
    private const int MaxPendingRenames = 10_000;

    private static readonly TimeSpan StateCacheTtl = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan UsnPollInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SnapshotSaveDebounce = TimeSpan.FromMinutes(10);
    private const int SnapshotSaveMutationThreshold = 500;
    private const int UnloadSaveMutationThreshold = 2_000;
    private const long FrnMapIdleTrimMs = 20_000;
    private const long VolumeIdleUnloadMs = 90_000;

    private readonly IPinyinInitials? _pinyin;
    private readonly ConcurrentDictionary<char, VolumeRuntime> _volumes = new();
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _stateGate = new();
    private NtfsServiceState _cachedState = NtfsServiceState.NotInstalled;
    private long _cachedStateTick;
    private Task? _syncLoop;
    private int _inFlightQueries;
    private readonly Dictionary<char, (CancellationTokenSource Stop, Task<bool> Ready)> _loading = [];
    private readonly ConcurrentDictionary<char, byte> _rebuild = new();
    private CancellationTokenSource? _prewarm;
    private Task<NtfsServiceState>? _probe;
    private readonly object _activity = new();
    private bool _releasePending;
    private bool _pendingCompact = true;
    private volatile bool _disposed;

    public string? LastError { get; private set; }
    public event Action? StateChanged;
    public event Action<IReadOnlyList<string>>? DirectoriesChanged;

    private sealed class VolumeRuntime(char driveLetter, CompactNameIndex index)
    {
        public char DriveLetter { get; } = driveLetter;
        public CompactNameIndex Index { get; } = index;
        public readonly SemaphoreSlim Sync = new(1, 1);
        public bool Dirty;
        public HashSet<ulong>? PendingRenames;

        public void PairRenames(IReadOnlyList<NtfsIndexProtocol.UsnChangeRecord> records)
        {
            // A matching NEW_NAME normally follows immediately, possibly in the
            // next reply. Do not persist a checkpoint that splits a rename pair.
            foreach (var record in records)
            {
                var frn48 = record.Frn & FrnMask48;
                if ((record.Reason & NtfsIndexProtocol.ReasonRenamedOldName) != 0)
                {
                    PendingRenames ??= [];
                    PendingRenames.Add(frn48);
                }
                if ((record.Reason & (NtfsIndexProtocol.ReasonRenamedNewName | NtfsIndexProtocol.ReasonFileDelete)) != 0)
                    PendingRenames?.Remove(frn48);
            }
            if (PendingRenames?.Count > MaxPendingRenames)
                throw new InvalidDataException("USN rename backlog exceeded");
            if (PendingRenames?.Count == 0) PendingRenames = null;
        }
        public int PendingMutations;
        public long LastSavedTick = Environment.TickCount64;
        public long LastQueryTick = Environment.TickCount64;
        public bool SyncPausedForIdle;
    }

    private static string InstalledServiceExePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MExplorer", "IndexService", "MExplorer.IndexService.exe");

    private static string BundledServiceExePath =>
        Path.Combine(AppContext.BaseDirectory, "MExplorer.IndexService.exe");

    public WindowsNtfsIndexProvider(IPinyinInitials? pinyin = null)
    {
        _pinyin = pinyin;
    }

    public NtfsServiceState GetServiceState(bool forceRefresh = false)
    {
        Task<NtfsServiceState> probe;
        lock (_stateGate)
        {
            if (!forceRefresh && _cachedStateTick != 0 && Environment.TickCount64 - _cachedStateTick < StateCacheTtl.TotalMilliseconds)
                return _cachedState;
            if (forceRefresh || _probe is not { IsCompleted: false })
                _probe = Task.Run(ProbeServiceState);
            probe = _probe;
        }
        var next = probe.GetAwaiter().GetResult();
        var notify = false;
        lock (_stateGate)
        {
            if (_probe != probe) return _cachedState;
            if (_cachedState != next)
            {
                _cachedState = next;
                notify = true;
            }
            _cachedStateTick = Environment.TickCount64;
        }
        if (notify)
            StateChanged?.Invoke();
        return next;
    }

    private NtfsServiceState ProbeServiceState()
    {
        if (!OperatingSystem.IsWindows())
            return NtfsServiceState.NotSupported;

        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm != IntPtr.Zero)
        {
            try
            {
                var svc = OpenServiceW(scm, NtfsIndexProtocol.ServiceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero)
                {
                    var err = (uint)Marshal.GetLastPInvokeError();
                    if (err != ERROR_SERVICE_DOES_NOT_EXIST)
                        LastError = $"SCM open service error ({err})";
                }
                else
                {
                    try
                    {
                        if (QueryServiceStatus(svc, out var status))
                        {
                            LastError = null;
                            if (status.dwCurrentState == SERVICE_RUNNING)
                                return NtfsServiceState.Running;
                            return NtfsServiceState.Stopped;
                        }
                    }
                    finally
                    {
                        CloseServiceHandle(svc);
                    }
                }
            }
            finally
            {
                CloseServiceHandle(scm);
            }
        }

        return WindowsNtfsIndexNative.IsCurrentProcessElevated()
            ? NtfsServiceState.DirectAdmin
            : NtfsServiceState.NotInstalled;
    }

    public bool SupportsVolume(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return false;
            var drive = new DriveInfo(root);
            return drive.DriveType == DriveType.Fixed
                   && drive.IsReady
                   && string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool HasReadyIndex(string path)
    {
        if (!TryGetDriveLetter(path, out var letter))
            return false;
        return _volumes.TryGetValue(letter, out var runtime) && runtime.Index.Current != null;
    }

    public long GetSnapshotBytes(string path)
    {
        if (!TryGetDriveLetter(path, out var letter))
            return 0;
        var snapshotPath = GetSnapshotPath(letter);
        if (!CompactNameIndex.HasValidSnapshotHeader(snapshotPath))
            return 0;
        try { return new FileInfo(snapshotPath).Length; }
        catch { return 0; }
    }

    public async Task<bool> BuildOrRefreshVolumeAsync(string path, CancellationToken ct = default)
    {
        var ok = await EnsureVolumeReadyAsync(path, ct).ConfigureAwait(false);
        if (!ok || !TryGetDriveLetter(path, out var letter))
            return false;
        if (_volumes.TryGetValue(letter, out var runtime) && runtime.Index.Current is { } snap)
        {
            var needsSave = runtime.Dirty || !snap.HasSortedFrnIndex;
            if (needsSave && runtime.PendingRenames == null)
            {
                await runtime.Sync.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (SaveSnapshotQuiet(GetSnapshotPath(letter), runtime.Index, ct))
                    {
                        runtime.Dirty = false;
                        runtime.PendingMutations = 0;
                        runtime.LastSavedTick = Environment.TickCount64;
                        _rebuild.TryRemove(letter, out _);
                    }
                }
                finally
                {
                    runtime.Sync.Release();
                }
            }
        }
        return true;
    }

    public Task<bool> EnsureVolumeReadyAsync(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryGetDriveLetter(path, out var drive)) return Task.FromResult(false);
        lock (_activity)
        {
            if (_disposed) return Task.FromResult(false);
            _releasePending = false;
            if (!_loading.TryGetValue(drive, out var load) || load.Stop.IsCancellationRequested)
            {
                var stop = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                load = (stop, LoadAsync(stop));
                _loading[drive] = load;
            }
            return load.Ready.WaitAsync(ct);
        }

        async Task<bool> LoadAsync(CancellationTokenSource owner)
        {
            try { return await EnsureVolumeReadyCoreAsync(path, false, owner.Token).ConfigureAwait(false); }
            finally
            {
                lock (_activity)
                {
                    if (_loading.TryGetValue(drive, out var current) && current.Stop == owner) _loading.Remove(drive);
                    owner.Dispose();
                }
            }
        }
    }

    private async Task<bool> EnsureVolumeReadyCoreAsync(string path, bool prewarm, CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ct.ThrowIfCancellationRequested();
        if (!SupportsVolume(path) || !TryGetDriveLetter(path, out var letter))
            return false;

        var state = GetServiceState();
        if (state is not (NtfsServiceState.Running or NtfsServiceState.DirectAdmin))
            return false;

        if (!BeginActivity(!prewarm, ct)) return false;
        try
        {
            if (_volumes.TryGetValue(letter, out var existing) && existing.Index.Current != null)
            {
                var wasPaused = existing.SyncPausedForIdle;
                existing.LastQueryTick = Environment.TickCount64;
                existing.SyncPausedForIdle = false;
                if (wasPaused)
                    await SyncSingleVolumeAsync(existing, state == NtfsServiceState.Running, ct).ConfigureAwait(false);
                if (!_volumes.TryGetValue(letter, out var afterSync) || afterSync != existing) return false;
                EnsureSyncLoopRunning();
                return true;
            }

            await _initGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_volumes.TryGetValue(letter, out existing) && existing.Index.Current != null)
                {
                    existing.LastQueryTick = Environment.TickCount64;
                    existing.SyncPausedForIdle = false;
                    EnsureSyncLoopRunning();
                    return true;
                }

                var rootPath = $"{letter}:\\";
                var useService = state == NtfsServiceState.Running;

                // 1. Try loading warm MXI5 snapshot via read-only MemoryMappedFile and replaying USN delta.
                var snapshotPath = GetSnapshotPath(letter);
                var loaded = _rebuild.ContainsKey(letter) ? null :
                    await Task.Run(() => CompactNameIndex.TryLoadMappedSnapshot(snapshotPath, ct), ct).ConfigureAwait(false);
                if (loaded != null)
                {
                    var index = new CompactNameIndex();
                    index.SetSnapshot(loaded);
                    var published = false;
                    try
                    {
                        var curUsn = (long)loaded.Checkpoint;
                        var pages = 0;
                        long deltaBytes = 0;
                        VolumeRuntime? runtime = null;
                        var caughtUp = false;
                        while (pages < MaxUsnCatchUpPages && deltaBytes < MaxUsnCatchUpBytes)
                        {
                            var replay = await ReadUsnDeltaAsync(letter, loaded.JournalId, curUsn, useService, ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                            if (replay is not { Status: NtfsIndexProtocol.StatusCode.Ok })
                            {
                                caughtUp = false;
                                break;
                            }
                            caughtUp = true;
                            runtime ??= new VolumeRuntime(letter, index);
                            pages++;
                            var records = replay.Value.Records;
                            if (records.Count > 0 || replay.Value.NextUsn > curUsn)
                            {
                                runtime.PairRenames(records);
                                var changed = index.ApplyUsnChanges(records, (ulong)Math.Max(0, replay.Value.NextUsn), _pinyin, out var mutated);
                                if (changed.Count > 0) DirectoriesChanged?.Invoke(changed);
                                if (mutated)
                                {
                                    runtime.Dirty = true;
                                    runtime.PendingMutations += Math.Max(1, records.Count);
                                }
                                foreach (var r in records) deltaBytes += 34L + r.Name.Length * 2L;
                            }
                            var prevUsn = curUsn;
                            curUsn = replay.Value.NextUsn;
                            if (runtime.PendingRenames == null && (records.Count == 0 || curUsn <= prevUsn))
                                break;
                            if (curUsn <= prevUsn)
                                break;
                        }
                        if (caughtUp && runtime != null)
                        {
                            ct.ThrowIfCancellationRequested();
                            _volumes[letter] = runtime;
                            published = true;
                            EnsureSyncLoopRunning();
                            return true;
                        }
                    }
                    catch (InvalidDataException) { _rebuild[letter] = 0; }
                    finally
                    {
                        if (!published) index.Dispose();
                    }
                }
                if (prewarm) return false;

                // 2. Cold build via chunked native streaming MFT directly to mapped MXI file (zero LOH build heap).
                using var builder = new CompactNameIndex.StreamingMftBuilder(rootPath, _pinyin);
                var buildOk = false;
                ulong volumeSerial = 0;
                ulong journalId = 0;
                long nextUsn = 0;

                if (useService)
                {
                    (buildOk, volumeSerial, journalId, nextUsn) = await StreamMftViaPipeAsync(letter, builder, ct).ConfigureAwait(false);
                }
                else
                {
                    buildOk = await Task.Run(() =>
                    {
                        var ok = WindowsNtfsIndexNative.TryStreamEnumerateMft(
                            rootPath,
                            out volumeSerial,
                            out journalId,
                            out nextUsn,
                            (frn, parentFrn, attrs, utf16Bytes) => builder.AddRawRecord(frn, parentFrn, attrs, utf16Bytes),
                            ct);
                        return ok;
                    }, ct).ConfigureAwait(false);
                }

                if (!buildOk)
                {
                    LastError = "NTFS MFT enumeration failed.";
                    return false;
                }

                CompactNameIndex.Snapshot snapshot;
                try
                {
                    snapshot = await Task.Run(
                        () => builder.FinishToMappedFile(snapshotPath, volumeSerial, journalId, (ulong)Math.Max(0, nextUsn), ct),
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LastError = ex.Message;
                    return false;
                }

                var newIndex = new CompactNameIndex();
                newIndex.SetSnapshot(snapshot);
                if (ct.IsCancellationRequested) { newIndex.Dispose(); ct.ThrowIfCancellationRequested(); }
                _rebuild.TryRemove(letter, out _);
                _volumes[letter] = new VolumeRuntime(letter, newIndex) { Dirty = false };
                EnsureSyncLoopRunning();
                return true;
            }
            finally
            {
                _initGate.Release();
            }
        }
        finally
        {
            EndActivity();
        }
    }

    public async Task<IReadOnlyList<SearchEntry>?> QueryAsync(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default)
    {
        if (!TryGetDriveLetter(scopeRoot, out var letter))
            return null;

        if (!BeginActivity(true, ct)) return null;
        try
        {
            if (!_volumes.TryGetValue(letter, out var runtime) || runtime.Index.Current == null)
                return null;

            runtime.LastQueryTick = Environment.TickCount64;
            runtime.SyncPausedForIdle = false;

            var rawHits = await Task.Run(
                () => runtime.Index.Search(scopeRoot, query, options, limit, ct),
                ct).ConfigureAwait(false);
            if (rawHits.Count == 0)
                return rawHits;

            // Lazily hydrate real Size / Created / Modified ONLY for the returned top hits (avoids scanning HDDs).
            return await Task.Run(() => HydrateEntryMetadata(rawHits, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            EndActivity();
        }
    }

    private static List<SearchEntry> HydrateEntryMetadata(IReadOnlyList<SearchEntry> hits, CancellationToken ct)
    {
        var result = new List<SearchEntry>(hits.Count);
        for (var i = 0; i < hits.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var h = hits[i];
            if (GetFileAttributesExW(h.Path, GetFileExInfoStandard, out var data))
            {
                var size = h.IsDirectory ? 0L : (((long)data.nFileSizeHigh << 32) | data.nFileSizeLow);
                var created = FileTimeToTicks(data.ftCreationTime);
                var modified = FileTimeToTicks(data.ftLastWriteTime);
                result.Add(h with { Size = size, CreatedTicks = created, ModifiedTicks = modified });
            }
            else
            {
                result.Add(h);
            }
        }
        return result;
    }

    private static long FileTimeToTicks(FILETIME ft)
    {
        var raw = ((long)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
        if (raw <= 0) return 0;
        try { return DateTime.FromFileTimeUtc(raw).Ticks; }
        catch (ArgumentOutOfRangeException) { return 0; }
    }

    public Task<bool> InstallServiceWithUacAsync(CancellationToken ct = default)
    {
        var src = File.Exists(BundledServiceExePath) ? BundledServiceExePath : InstalledServiceExePath;
        if (!File.Exists(src))
        {
            LastError = MacExplorer.Services.Impl.LocalizationText.Get("search.ntfs.helper_missing");
            return Task.FromResult(false);
        }
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (string.IsNullOrWhiteSpace(sid))
            return Task.FromResult(false);
        return RunElevatedServiceCommandAsync(src, $"--install --user-sid \"{sid}\" --source \"{src}\"", ct);
    }

    public Task<bool> StartServiceWithUacAsync(CancellationToken ct = default)
        => RunElevatedServiceCommandAsync(InstalledServiceExePath, "--start", ct);

    public async Task<bool> StopServiceWithUacAsync(CancellationToken ct = default)
    {
        var ok = await RunElevatedServiceCommandAsync(InstalledServiceExePath, "--stop", ct).ConfigureAwait(false);
        if (ok) ReleaseInMemoryCache();
        return ok;
    }

    public async Task<bool> UninstallServiceWithUacAsync(CancellationToken ct = default)
    {
        var ok = await RunElevatedServiceCommandAsync(InstalledServiceExePath, "--uninstall", ct).ConfigureAwait(false);
        if (ok)
            ReleaseInMemoryCache();
        return ok;
    }

    public void NotifySearchActive(string? scopeRoot = null)
    {
        if (_disposed || !OperatingSystem.IsWindows())
            return;

        var state = GetServiceState();
        if (state is not (NtfsServiceState.Running or NtfsServiceState.DirectAdmin))
            return;

        var target = !string.IsNullOrWhiteSpace(scopeRoot) && SupportsVolume(scopeRoot)
            ? scopeRoot
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(target) || !SupportsVolume(target) || HasReadyIndex(target))
            return;

        CancellationTokenSource pending;
        lock (_activity)
        {
            if (_disposed || _prewarm != null) return;
            _releasePending = false;
            pending = _prewarm = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        }
        _ = Task.Run(async () =>
        {
            try { await EnsureVolumeReadyCoreAsync(target, true, pending.Token).ConfigureAwait(false); }
            catch { /* Best-effort prewarm; search will retry if needed */ }
            finally
            {
                lock (_activity)
                {
                    if (_prewarm == pending) _prewarm = null;
                    pending.Dispose();
                }
            }
        });
    }

    private bool BeginActivity(bool foreground, CancellationToken ct)
    {
        lock (_activity)
        {
            if (_disposed || ct.IsCancellationRequested || !foreground && _releasePending) return false;
            if (foreground) _releasePending = false;
            _inFlightQueries++;
            return true;
        }
    }

    private void EndActivity()
    {
        List<VolumeRuntime>? detached = null;
        bool compact = true;
        lock (_activity)
        {
            if (--_inFlightQueries == 0 && _releasePending)
                (detached, compact) = DetachAllLocked();
        }
        if (detached != null)
            FinalizeUnload(detached, compact, save: true);
    }

    public void ReleaseInMemoryCache(bool compactMemory = true)
    {
        List<VolumeRuntime>? detached = null;
        lock (_activity)
        {
            _prewarm?.Cancel();
            foreach (var load in _loading.Values) load.Stop.Cancel();
            _releasePending = true;
            _pendingCompact = compactMemory;
            if (_inFlightQueries == 0)
                (detached, _) = DetachAllLocked();
        }
        if (detached != null)
            FinalizeUnload(detached, compactMemory, save: true);
    }

    private (List<VolumeRuntime> Detached, bool Compact) DetachAllLocked()
    {
        _releasePending = false;
        var compact = _pendingCompact;
        var detached = new List<VolumeRuntime>(_volumes.Count);
        foreach (var runtime in _volumes.Values)
        {
            if (_volumes.TryRemove(new KeyValuePair<char, VolumeRuntime>(runtime.DriveLetter, runtime)))
                detached.Add(runtime);
        }
        return (detached, compact);
    }

    private void Unload(VolumeRuntime runtime, bool compact, bool save = true)
    {
        if (!_volumes.TryRemove(new KeyValuePair<char, VolumeRuntime>(runtime.DriveLetter, runtime))) return;
        FinalizeUnload(runtime, compact, save);
    }

    private static void FinalizeUnload(List<VolumeRuntime> detached, bool compact, bool save)
    {
        foreach (var runtime in detached)
            FinalizeUnload(runtime, compact, save);
    }

    private static void FinalizeUnload(VolumeRuntime runtime, bool compact, bool save)
    {
        var snap = runtime.Index.Current;
        var count = runtime.Index.Count;
        var wasMapped = snap?.IsMapped == true;
        var managedBytes = snap?.EstimatedBytes ?? 0L;
        var needsSortedFrnUpgrade = snap is { HasFrns: true, HasSortedFrnIndex: false };
        var shouldSave = save && runtime.PendingRenames == null && (
            needsSortedFrnUpgrade
            || (runtime.Dirty && (
                runtime.PendingMutations >= UnloadSaveMutationThreshold
                || (snap != null && snap.TombstoneRatio > 0.05)
                || Environment.TickCount64 - runtime.LastSavedTick >= SnapshotSaveDebounce.TotalMilliseconds)));
        if (shouldSave)
            SaveSnapshotQuiet(GetSnapshotPath(runtime.DriveLetter), runtime.Index);
        runtime.Index.Dispose();
        if (compact && (!wasMapped || managedBytes >= 4L * 1024 * 1024))
            MemoryPressureRelief.Current.NotifyLargeDirectoryLeft(count);
    }

    private async Task<bool> RunElevatedServiceCommandAsync(string exePath, string arguments, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(exePath))
            return false;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments,
                Verb = "runas",
                UseShellExecute = true,
                CreateNoWindow = true
            });
            if (proc == null)
                return false;

            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            GetServiceState(forceRefresh: true);
            return proc.ExitCode == 0;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            GetServiceState(forceRefresh: true);
            return false;
        }
    }

    private void EnsureSyncLoopRunning()
    {
        if (_disposed || Volatile.Read(ref _syncLoop) != null) return;
        lock (_stateGate)
        {
            if (_syncLoop == null && !_disposed)
                Volatile.Write(ref _syncLoop, Task.Run(() => SyncUsnLoopAsync(_lifetime.Token)));
        }
    }

    private async Task SyncUsnLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(UsnPollInterval, ct).ConfigureAwait(false);
                lock (_stateGate)
                {
                    if (_volumes.IsEmpty) { _syncLoop = null; return; }
                }
                if (!BeginActivity(false, ct)) continue;
                try { await SyncVolumesAsync(ct).ConfigureAwait(false); }
                finally { EndActivity(); }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch { /* Ignore transient pipe/volume hiccups */ }
        }
    }

    private async Task SyncVolumesAsync(CancellationToken ct)
    {
        var state = GetServiceState();
        if (state is not (NtfsServiceState.Running or NtfsServiceState.DirectAdmin))
            return;

        var useService = state == NtfsServiceState.Running;
        foreach (var runtime in _volumes.Values)
        {
            ct.ThrowIfCancellationRequested();
            var snap = runtime.Index.Current;
            if (snap == null) continue;

            var idleMs = Environment.TickCount64 - runtime.LastQueryTick;
            if (idleMs >= VolumeIdleUnloadMs)
            {
                VolumeRuntime? detached = null;
                lock (_activity)
                {
                    if (_inFlightQueries == 1
                        && _volumes.TryRemove(new KeyValuePair<char, VolumeRuntime>(runtime.DriveLetter, runtime)))
                        detached = runtime;
                }
                if (detached != null)
                    FinalizeUnload(detached, compact: true, save: true);
                continue;
            }

            if (idleMs >= FrnMapIdleTrimMs)
            {
                runtime.SyncPausedForIdle = true;
                runtime.Index.TrimFrnMap();
                continue;
            }

            await SyncSingleVolumeAsync(runtime, useService, ct).ConfigureAwait(false);
        }
    }

    private async Task SyncSingleVolumeAsync(VolumeRuntime runtime, bool useService, CancellationToken ct)
    {
        await runtime.Sync.WaitAsync(ct).ConfigureAwait(false);
        try { await ReplayAsync(runtime, useService, ct).ConfigureAwait(false); }
        catch (InvalidDataException)
        {
            // The protocol has no per-directory replay. Recover through MFT on
            // the next request without replacing the last complete disk image.
            _rebuild[runtime.DriveLetter] = 0;
            Unload(runtime, true, save: false);
        }
        finally { runtime.Sync.Release(); }
    }

    private async Task ReplayAsync(VolumeRuntime runtime, bool useService, CancellationToken ct)
    {
        var snap = runtime.Index.Current;
        if (snap == null) return;

        var pages = 0;
        long deltaBytes = 0;
        while (pages < MaxUsnCatchUpPages && deltaBytes < MaxUsnCatchUpBytes)
        {
            var curUsn = (long)snap.Checkpoint;
            var delta = await ReadUsnDeltaAsync(runtime.DriveLetter, snap.JournalId, curUsn, useService, ct).ConfigureAwait(false);
            if (delta == null) return;

            if (delta.Value.Status == NtfsIndexProtocol.StatusCode.JournalReset)
            {
                Unload(runtime, true, save: false);
                return;
            }

            if (delta.Value.Status != NtfsIndexProtocol.StatusCode.Ok) return;
            pages++;
            var records = delta.Value.Records;
            runtime.PairRenames(records);
            if (records.Count > 0 || delta.Value.NextUsn > curUsn)
            {
                var changedDirs = runtime.Index.ApplyUsnChanges(
                    records,
                    (ulong)Math.Max(0, delta.Value.NextUsn),
                    _pinyin,
                    out var mutated);
                if (mutated)
                {
                    runtime.Dirty = true;
                    runtime.PendingMutations++;
                }
                if (changedDirs.Count > 0)
                    DirectoriesChanged?.Invoke(changedDirs);
                foreach (var r in records) deltaBytes += 34L + r.Name.Length * 2L;
            }
            if (runtime.PendingRenames == null || delta.Value.NextUsn <= curUsn)
                break;
            snap = runtime.Index.Current;
            if (snap == null) return;
        }

        if (runtime.Dirty && runtime.PendingRenames == null
            && (runtime.PendingMutations >= SnapshotSaveMutationThreshold
                || Environment.TickCount64 - runtime.LastSavedTick >= SnapshotSaveDebounce.TotalMilliseconds))
        {
            if (!SaveSnapshotQuiet(GetSnapshotPath(runtime.DriveLetter), runtime.Index, ct)) return;
            runtime.Dirty = false;
            runtime.PendingMutations = 0;
            runtime.LastSavedTick = Environment.TickCount64;
        }
    }

    private static async Task<(bool Ok, ulong VolumeSerial, ulong JournalId, long NextUsn)> StreamMftViaPipeAsync(
        char driveLetter, CompactNameIndex.StreamingMftBuilder builder, CancellationToken ct)
    {
        using var pipe = new NamedPipeClientStream(".", NtfsIndexProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(3000, ct).ConfigureAwait(false);
        if (!VerifyPipeServerIsLocalSystem(pipe))
            return (false, 0, 0, 0);
        var req = NtfsIndexProtocol.EncodeDriveRequest(driveLetter);
        await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.EnumerateMft, NtfsIndexProtocol.StatusCode.Ok, req, ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            var frame = await NtfsIndexProtocol.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
            if (frame == null)
                return (false, 0, 0, 0);

            var (header, payload) = frame.Value;
            if (header.Op == NtfsIndexProtocol.OpCode.EnumerateMftChunk && header.Status == NtfsIndexProtocol.StatusCode.Ok)
            {
                if (!NtfsIndexProtocol.TryDecodeMftChunk(payload, (frn, parentFrn, attrs, nameBytes) =>
                        builder.AddRawRecord(frn, parentFrn, attrs, nameBytes)))
                {
                    return (false, 0, 0, 0);
                }
                continue;
            }
            if (header.Op == NtfsIndexProtocol.OpCode.EnumerateMftEnd)
            {
                if (header.Status != NtfsIndexProtocol.StatusCode.Ok)
                    return (false, 0, 0, 0);
                if (NtfsIndexProtocol.TryDecodeMftEnd(payload, out var serial, out var journalId, out var nextUsn))
                    return (true, serial, journalId, nextUsn);
                return (false, 0, 0, 0);
            }
            return (false, 0, 0, 0);
        }
        return (false, 0, 0, 0);
    }

    private static async Task<NtfsIndexProtocol.UsnDeltaResult?> ReadUsnDeltaAsync(
        char driveLetter, ulong journalId, long startUsn, bool useService, CancellationToken ct)
    {
        if (!useService)
            return await Task.Run(() => WindowsNtfsIndexNative.ReadUsnJournal(driveLetter, journalId, startUsn), ct).ConfigureAwait(false);

        try
        {
            using var pipe = new NamedPipeClientStream(".", NtfsIndexProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);
            if (!VerifyPipeServerIsLocalSystem(pipe))
                return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.AccessDenied, journalId, startUsn, []);
            var req = NtfsIndexProtocol.EncodeReadUsnRequest(driveLetter, journalId, startUsn, 256 * 1024);
            await NtfsIndexProtocol.WriteFrameAsync(pipe, NtfsIndexProtocol.OpCode.ReadUsn, NtfsIndexProtocol.StatusCode.Ok, req, ct).ConfigureAwait(false);
            var frame = await NtfsIndexProtocol.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
            if (frame == null) return null;
            var (header, payload) = frame.Value;
            if (header.Op != NtfsIndexProtocol.OpCode.ReadUsn) return null;
            if (NtfsIndexProtocol.TryDecodeUsnDelta(payload, out var outJournal, out var nextUsn, out var records))
                return new NtfsIndexProtocol.UsnDeltaResult(header.Status, outJournal, nextUsn, records);
            return new NtfsIndexProtocol.UsnDeltaResult(NtfsIndexProtocol.StatusCode.IoError, journalId, startUsn, []);
        }
        catch
        {
            return null;
        }
    }

    private static string GetSnapshotPath(char driveLetter)
        => Path.Combine(RuntimePaths.DataDirectory, $"ntfs-index-{char.ToUpperInvariant(driveLetter)}.mxi");

    private static bool SaveSnapshotQuiet(string path, CompactNameIndex index, CancellationToken ct = default)
    {
        try { return index.SaveSnapshot(path, ct); }
        catch { return false; }
    }

    private static bool TryGetDriveLetter(string path, out char driveLetter)
    {
        driveLetter = '\0';
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return false;
            var letter = char.ToUpperInvariant(root[0]);
            if (!NtfsIndexProtocol.IsValidDriveLetter(letter))
                return false;
            driveLetter = letter;
            return true;
        }
        catch { return false; }
    }

    private static bool VerifyPipeServerIsLocalSystem(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows())
            return true;
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var serverPid) || serverPid == 0)
            return false;

        var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, serverPid);
        if (process == IntPtr.Zero)
        {
            var err = (uint)Marshal.GetLastPInvokeError();
            return err == ERROR_ACCESS_DENIED && serverPid == QueryRunningServicePid();
        }
        try
        {
            if (!OpenProcessToken(process, TOKEN_QUERY, out var token))
            {
                var err = (uint)Marshal.GetLastPInvokeError();
                return err == ERROR_ACCESS_DENIED && serverPid == QueryRunningServicePid();
            }
            try
            {
                GetTokenInformation(token, TokenUserClass, IntPtr.Zero, 0, out var needed);
                if (needed == 0 || needed > 4096)
                    return false;
                var buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(token, TokenUserClass, buffer, needed, out _))
                        return false;
                    var sidPtr = Marshal.ReadIntPtr(buffer);
                    if (sidPtr == IntPtr.Zero)
                        return false;
                    return new SecurityIdentifier(sidPtr).IsWellKnown(WellKnownSidType.LocalSystemSid);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            finally
            {
                CloseHandle(token);
            }
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static uint QueryRunningServicePid()
    {
        var scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return 0;
        try
        {
            var svc = OpenServiceW(scm, NtfsIndexProtocol.ServiceName, SERVICE_QUERY_STATUS);
            if (svc == IntPtr.Zero) return 0;
            try
            {
                if (QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, out var status, (uint)Marshal.SizeOf<SERVICE_STATUS_PROCESS>(), out _)
                    && status.dwCurrentState == SERVICE_RUNNING)
                    return status.dwProcessId;
                return 0;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public void Dispose()
    {
        List<VolumeRuntime>? detached = null;
        lock (_activity)
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _prewarm?.Cancel();
            foreach (var load in _loading.Values) load.Stop.Cancel();
            _releasePending = true;
            _pendingCompact = false;
            if (_inFlightQueries == 0)
                (detached, _) = DetachAllLocked();
        }
        if (detached != null)
            FinalizeUnload(detached, compact: false, save: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
        public uint dwProcessId;
        public uint dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WIN32_FILE_ATTRIBUTE_DATA
    {
        public uint dwFileAttributes;
        public FILETIME ftCreationTime;
        public FILETIME ftLastAccessTime;
        public FILETIME ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(IntPtr hService, int infoLevel, out SERVICE_STATUS_PROCESS lpBuffer, uint cbBufSize, out uint pcbBytesNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle Pipe, out uint ServerProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, uint tokenInformationLength, out uint returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetFileAttributesExW(string lpFileName, int fInfoLevelId, out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);
}
