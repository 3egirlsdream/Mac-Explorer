using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.Services;

internal readonly record struct MemoryPressureSnapshot(
    long? FootprintBytes,
    long HeapBytes,
    long FragmentedBytes,
    long CommittedBytes = 0)
{
    internal long CommittedExcessBytes => CommittedBytes > HeapBytes ? CommittedBytes - HeapBytes : 0L;
    internal long ReclaimableBytes => FragmentedBytes + CommittedExcessBytes;
}

internal readonly record struct WindowCompactionReadiness(
    bool AllWindowsOccluded,
    bool AnyWindowBusy);

/// <summary>
/// Reclaims managed heap fragmentation and graphics caches safely after tab closes/pane shrinks
/// and while all application windows are minimized or occluded.
/// </summary>
internal sealed class MemoryPressureRelief : IDisposable
{
    internal const string EnabledSettingKey = "memory_pressure_relief_enabled";
    internal const long DefaultIdleFootprintThresholdBytes = 220L * 1024 * 1024;
    internal const long DefaultIdleFragmentationThresholdBytes = 16L * 1024 * 1024;
    internal const long DefaultPostCloseFragmentationThresholdBytes = 24L * 1024 * 1024;
    internal const long DefaultPaneShrinkFragmentationThresholdBytes = 24L * 1024 * 1024;
    internal const long DefaultCommittedExcessFloorBytes = 256L * 1024 * 1024;
    internal const int MaxPostCloseDeferrals = 6;

    internal static readonly TimeSpan DefaultIdleCooldown = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan DefaultForegroundIdleUserThreshold = TimeSpan.FromSeconds(45);
    internal static readonly TimeSpan DefaultForegroundIdleCooldown = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DefaultPostCloseCooldown = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan DefaultNonBlockingGcCooldown = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan DefaultPostCloseDebounce = TimeSpan.FromMilliseconds(2500);
    internal static readonly TimeSpan DefaultPostCloseUserIdle = TimeSpan.FromSeconds(3);
    internal static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(30);

    internal static MemoryPressureRelief Current { get; } = new();

    private readonly Func<DateTime> _utcNow;
    private readonly Func<MemoryPressureSnapshot> _readMemory;
    private readonly Func<Task<WindowCompactionReadiness>> _readWindows;
    private readonly Func<bool, Task> _trimCaches;
    private readonly Func<Task> _releaseOccludedGraphics;
    private readonly Action<bool> _collectGc;
    private readonly Action<bool> _trimWorkingSet;
    private readonly Action _trimNativeHeap;
    private readonly bool _usesDefaultGc;
    private readonly bool _usesDefaultTrim;
    private readonly Func<bool> _isEnabled;
    private readonly long _idleFootprintThresholdBytes;
    private readonly long _idleFragmentationThresholdBytes;
    private readonly long _postCloseFragmentationThresholdBytes;
    private readonly long _paneShrinkFragmentationThresholdBytes;
    private readonly TimeSpan _idleCooldown;
    private readonly TimeSpan _postCloseCooldown;
    private readonly TimeSpan _nonBlockingGcCooldown;
    private readonly TimeSpan _postCloseDebounce;
    private readonly TimeSpan _postCloseUserIdle;

    private readonly object _gate = new();
    private Timer? _pollTimer;
    private Timer? _postCloseTimer;
    private int _running;
    public const long DefaultPreviewCloseGcThresholdBytes = 4L * 1024 * 1024;
    private int _pendingClosedTabs;
    private int _pendingReclaimedSlots;
    private int _pendingLargeDirLeft;
    private long _pendingPreviewReleasedBytes;
    private bool _pendingAllPreviewsClosed;
    private int _postCloseDeferralCount;
    private long _lastPostCompactCommittedExcessBytes;
    private long _lastUserActivityUtcTicks = DateTime.UtcNow.Ticks;
    private DateTime _lastCompactionUtc = DateTime.MinValue;
    private DateTime _lastNonBlockingGcUtc = DateTime.MinValue;
    private DateTime _lastIdleNativeTrimUtc = DateTime.MinValue;
    private DateTime _lastForegroundIdleReliefUtc = DateTime.MinValue;
    private bool _stopped;
    private bool _disposed;

    internal MemoryPressureRelief(
        Func<DateTime>? utcNow = null,
        Func<MemoryPressureSnapshot>? readMemory = null,
        Func<Task<WindowCompactionReadiness>>? readWindows = null,
        Func<Task>? trimCaches = null,
        Func<Task>? releaseOccludedGraphics = null,
        Action<bool>? collectGc = null,
        Func<bool>? isEnabled = null,
        long idleFootprintThresholdBytes = DefaultIdleFootprintThresholdBytes,
        long idleFragmentationThresholdBytes = DefaultIdleFragmentationThresholdBytes,
        long postCloseFragmentationThresholdBytes = DefaultPostCloseFragmentationThresholdBytes,
        long paneShrinkFragmentationThresholdBytes = DefaultPaneShrinkFragmentationThresholdBytes,
        TimeSpan? idleCooldown = null,
        TimeSpan? postCloseCooldown = null,
        TimeSpan? nonBlockingGcCooldown = null,
        TimeSpan? postCloseDebounce = null,
        TimeSpan? postCloseUserIdle = null,
        Func<bool, Task>? trimCachesWithMode = null,
        Action<bool>? trimWorkingSet = null,
        Action? trimNativeHeap = null)
    {
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _readMemory = readMemory ?? ReadProcessMemory;
        _readWindows = readWindows ?? ReadWindowReadinessAsync;
        _usesDefaultTrim = trimCachesWithMode == null && trimCaches == null;
        _trimCaches = trimCachesWithMode ?? (trimCaches != null ? _ => trimCaches() : TrimProcessCachesAsync);
        _releaseOccludedGraphics = releaseOccludedGraphics ?? ReleaseOccludedWindowGraphicsAsync;
        _usesDefaultGc = collectGc == null;
        _collectGc = collectGc ?? RunGcCollection;
        _trimWorkingSet = trimWorkingSet ?? MemoryDiagnostics.TrimPlatformWorkingSet;
        _trimNativeHeap = trimNativeHeap ?? MemoryDiagnostics.TrimNativeHeapIfSupported;
        _isEnabled = isEnabled ?? ReadIsEnabledFromSettings;
        _idleFootprintThresholdBytes = idleFootprintThresholdBytes;
        _idleFragmentationThresholdBytes = idleFragmentationThresholdBytes;
        _postCloseFragmentationThresholdBytes = postCloseFragmentationThresholdBytes;
        _paneShrinkFragmentationThresholdBytes = paneShrinkFragmentationThresholdBytes;
        _idleCooldown = idleCooldown ?? DefaultIdleCooldown;
        _postCloseCooldown = postCloseCooldown ?? DefaultPostCloseCooldown;
        _nonBlockingGcCooldown = nonBlockingGcCooldown ?? DefaultNonBlockingGcCooldown;
        _postCloseDebounce = postCloseDebounce ?? DefaultPostCloseDebounce;
        _postCloseUserIdle = postCloseUserIdle ?? DefaultPostCloseUserIdle;
        _lastUserActivityUtcTicks = _utcNow().Ticks;
    }

    internal DateTime LastCompactionUtc
    {
        get { lock (_gate) return _lastCompactionUtc; }
    }

    internal int PendingClosedTabs
    {
        get { lock (_gate) return _pendingClosedTabs; }
    }

    internal int PendingReclaimedSlots
    {
        get { lock (_gate) return _pendingReclaimedSlots; }
    }

    internal int PendingLargeDirectories
    {
        get { lock (_gate) return _pendingLargeDirLeft; }
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_disposed || _pollTimer != null) return;
            _stopped = false;
            _pollTimer = CreateSuppressedTimer(_ => _ = TryIdleCompactionAsync(), DefaultPollInterval, DefaultPollInterval);
        }
    }

    internal void Stop()
    {
        lock (_gate)
        {
            _stopped = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _postCloseTimer?.Dispose();
            _postCloseTimer = null;
            _pendingClosedTabs = 0;
            _pendingReclaimedSlots = 0;
            _pendingLargeDirLeft = 0;
            _pendingPreviewReleasedBytes = 0;
            _pendingAllPreviewsClosed = false;
            _postCloseDeferralCount = 0;
        }
    }

    internal void NotifyUserActivity()
        => Interlocked.Exchange(ref _lastUserActivityUtcTicks, _utcNow().Ticks);

    internal void NotifyLargeDirectoryLeft(int previousEntryCount)
    {
        if (previousEntryCount < 8_000 || !_isEnabled()) return;
        lock (_gate)
        {
            if (_disposed || _stopped) return;
            _pendingLargeDirLeft = Math.Max(_pendingLargeDirLeft, previousEntryCount);
            SchedulePostCloseTimerLocked();
        }
    }

    internal void NotifyPreviewClosed(long releasedBitmapBytes, bool allPreviewsClosed = false)
    {
        if (!_isEnabled()) return;
        if (releasedBitmapBytes < DefaultPreviewCloseGcThresholdBytes && !allPreviewsClosed)
            return;
        lock (_gate)
        {
            if (_disposed || _stopped) return;
            _pendingPreviewReleasedBytes += Math.Max(0, releasedBitmapBytes);
            if (allPreviewsClosed) _pendingAllPreviewsClosed = true;
            SchedulePostCloseTimerLocked(TimeSpan.FromMilliseconds(800));
        }
    }

    internal void NotifyTabClosed(int closedTabs = 1, int reclaimedSlots = 0)
    {
        if (!_isEnabled()) return;
        lock (_gate)
        {
            if (_disposed || _stopped) return;
            _pendingClosedTabs += Math.Max(0, closedTabs);
            _pendingReclaimedSlots += Math.Max(0, reclaimedSlots);
            SchedulePostCloseTimerLocked();
        }
    }

    internal Task<bool> NotifyEnteredTrayResidentAsync(CancellationToken cancellationToken = default)
        => RunTrayResidentReclamationAsync(cancellationToken);

    internal void NotifyEnteredTrayResident()
        => _ = RunTrayResidentReclamationAsync();

    internal async Task<bool> RunTrayResidentReclamationAsync(CancellationToken cancellationToken = default)
    {
        if (!CanRun() || cancellationToken.IsCancellationRequested)
            return false;

        // Wait briefly if another reclamation pass is already running so tray entry is never dropped.
        var waitDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (Interlocked.Exchange(ref _running, 1) != 0)
        {
            if (!CanRun() || cancellationToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= waitDeadline)
                return false;
            try { await Task.Delay(50, cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        try
        {
            lock (_gate)
            {
                if (_disposed || _stopped) return false;
                _pendingClosedTabs = 0;
                _pendingReclaimedSlots = 0;
                _pendingLargeDirLeft = 0;
                _pendingPreviewReleasedBytes = 0;
                _pendingAllPreviewsClosed = false;
                _postCloseDeferralCount = 0;
            }

            if (cancellationToken.IsCancellationRequested) return false;
            var readiness = await _readWindows().ConfigureAwait(false);
            if (!CanRun() || cancellationToken.IsCancellationRequested || !readiness.AllWindowsOccluded)
                return false;

            await _releaseOccludedGraphics().ConfigureAwait(false);
            if (!CanRun() || cancellationToken.IsCancellationRequested) return false;

            await _trimCaches(true).ConfigureAwait(false);
            if (!CanRun() || cancellationToken.IsCancellationRequested) return false;

            ExecuteCompaction("tray-resident", _readMemory(), drainFinalizers: _usesDefaultGc);
            if (_usesDefaultGc && !cancellationToken.IsCancellationRequested)
            {
                try { await MemoryCacheMaintenance.PurgeGpuCachesAsync(full: true).ConfigureAwait(false); }
                catch { }
            }

            if (!CanRun() || cancellationToken.IsCancellationRequested) return false;
            var afterWindows = await _readWindows().ConfigureAwait(false);
            if (!CanRun() || cancellationToken.IsCancellationRequested || !afterWindows.AllWindowsOccluded)
                return false;

            _trimWorkingSet(true);
            lock (_gate) _lastIdleNativeTrimUtc = _utcNow();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    internal async Task<bool> RunPostCloseReclamationAsync()
    {
        if (!CanRun() || !_isEnabled()) return false;
        if (Interlocked.Exchange(ref _running, 1) != 0)
        {
            ReschedulePostCloseIfPending();
            return false;
        }

        var closedTabs = 0;
        var reclaimedSlots = 0;
        var largeDirLeft = 0;
        var previewReleased = 0L;
        var allPreviewsClosed = false;
        var requeue = false;
        var deferredLargeDir = 0;
        var deferredClosedTabs = 0;
        var deferredReclaimedSlots = 0;
        var deferredPreviewReleased = 0L;
        var deferredAllPreviewsClosed = false;
        var deferredDelay = _postCloseDebounce;
        try
        {
            lock (_gate)
            {
                if (_disposed || _stopped) return false;
                closedTabs = _pendingClosedTabs;
                reclaimedSlots = _pendingReclaimedSlots;
                largeDirLeft = _pendingLargeDirLeft;
                previewReleased = _pendingPreviewReleasedBytes;
                allPreviewsClosed = _pendingAllPreviewsClosed;
                _pendingClosedTabs = 0;
                _pendingReclaimedSlots = 0;
                _pendingLargeDirLeft = 0;
                _pendingPreviewReleasedBytes = 0;
                _pendingAllPreviewsClosed = false;
            }
            if (closedTabs == 0 && reclaimedSlots == 0 && largeDirLeft == 0 && previewReleased == 0 && !allPreviewsClosed) return false;

            var readiness = await _readWindows().ConfigureAwait(false);
            if (!CanRun()) return false;
            if (readiness.AnyWindowBusy)
            {
                requeue = true;
                return false;
            }

            var now = _utcNow();
            if (largeDirLeft > 0)
            {
                // Leaving a huge directory strands large arrays on Gen2/LOH; still honor cooldown/idle/fragmentation
                // gates in foreground windows to avoid blocking UI stutter.
                var gateMemory = _readMemory();
                var sinceLargeCompaction = now - LastCompactionUtc;
                var sinceLargeInput = now - new DateTime(Interlocked.Read(ref _lastUserActivityUtcTicks), DateTimeKind.Utc);
                if (!CanRun()) return false;
                var gateReclaimable = EffectiveReclaimableBytes(gateMemory);
                if (readiness.AllWindowsOccluded
                    || (gateReclaimable >= _paneShrinkFragmentationThresholdBytes
                        && sinceLargeCompaction >= _postCloseCooldown
                        && sinceLargeInput >= _postCloseUserIdle))
                {
                    await _trimCaches(readiness.AllWindowsOccluded).ConfigureAwait(false);
                    if (!CanRun()) return false;
                    ExecuteCompaction("large-dir-left", _readMemory());
                    if (readiness.AllWindowsOccluded)
                        _trimWorkingSet(true);
                    else
                        _trimNativeHeap();
                    return true;
                }
                if (!readiness.AllWindowsOccluded
                    && gateReclaimable >= _paneShrinkFragmentationThresholdBytes
                    && TryClaimDeferralSlot())
                {
                    deferredDelay = ComputeDeferralDelay(_postCloseCooldown - sinceLargeCompaction, _postCloseUserIdle - sinceLargeInput);
                    deferredLargeDir = largeDirLeft;
                }
                if (closedTabs == 0 && reclaimedSlots == 0 && previewReleased == 0 && !allPreviewsClosed)
                {
                    if (deferredLargeDir == 0 && TryClaimNonBlockingGc(now))
                    {
                        await _trimCaches(readiness.AllWindowsOccluded).ConfigureAwait(false);
                        if (!CanRun()) return false;
                        _collectGc(false);
                    }
                    if (!readiness.AllWindowsOccluded)
                        _trimNativeHeap();
                    return false;
                }
            }

            // Evaluate cooldown/idle gates before waking the UI thread to trim caches or running Gen2.
            now = _utcNow();
            var sinceLastCompaction = now - LastCompactionUtc;
            var sinceUserInput = now - new DateTime(Interlocked.Read(ref _lastUserActivityUtcTicks), DateTimeKind.Utc);
            var before = _readMemory();
            var fragThreshold = reclaimedSlots > 0
                ? _paneShrinkFragmentationThresholdBytes
                : _postCloseFragmentationThresholdBytes;
            var reclaimable = EffectiveReclaimableBytes(before);
            var compactionEligible = reclaimable >= fragThreshold
                && sinceLastCompaction >= _postCloseCooldown
                && (readiness.AllWindowsOccluded || sinceUserInput >= _postCloseUserIdle);
            var nonBlockingGcEligible = CanClaimNonBlockingGc(now);

            if (!compactionEligible && !nonBlockingGcEligible)
            {
                var idleRemaining = readiness.AllWindowsOccluded ? TimeSpan.Zero : _postCloseUserIdle - sinceUserInput;
                if (reclaimable >= fragThreshold && TryClaimDeferralSlot())
                {
                    deferredDelay = ComputeDeferralDelay(_postCloseCooldown - sinceLastCompaction, idleRemaining);
                    deferredClosedTabs = closedTabs;
                    deferredReclaimedSlots = reclaimedSlots;
                    deferredPreviewReleased = previewReleased;
                    deferredAllPreviewsClosed = allPreviewsClosed;
                }
                if (allPreviewsClosed || previewReleased > 0)
                    _trimNativeHeap();
                return false;
            }

            if (readiness.AllWindowsOccluded)
            {
                await _releaseOccludedGraphics().ConfigureAwait(false);
                if (!CanRun()) return false;
            }
            await _trimCaches(readiness.AllWindowsOccluded).ConfigureAwait(false);
            if (!CanRun()) return false;
            if (!readiness.AllWindowsOccluded && _usesDefaultTrim && (allPreviewsClosed || previewReleased > 0))
            {
                // Release expired/scratch preview GPU textures without evicting active UI frames.
                try { await MemoryCacheMaintenance.PurgeGpuCachesAsync(full: false).ConfigureAwait(false); }
                catch { }
                if (!CanRun()) return false;
            }
            now = _utcNow();
            if (TryClaimNonBlockingGc(now))
            {
                // First perform a non-blocking Gen2 pass to drop dead tab graphs without UI stutter.
                _collectGc(false);
            }

            now = _utcNow();
            sinceLastCompaction = now - LastCompactionUtc;
            sinceUserInput = now - new DateTime(Interlocked.Read(ref _lastUserActivityUtcTicks), DateTimeKind.Utc);
            before = _readMemory();
            reclaimable = EffectiveReclaimableBytes(before);

            if (reclaimable < fragThreshold
                || sinceLastCompaction < _postCloseCooldown
                || (!readiness.AllWindowsOccluded && sinceUserInput < _postCloseUserIdle))
            {
                var idleRemaining = readiness.AllWindowsOccluded ? TimeSpan.Zero : _postCloseUserIdle - sinceUserInput;
                if (reclaimable >= fragThreshold && TryClaimDeferralSlot())
                {
                    deferredDelay = ComputeDeferralDelay(_postCloseCooldown - sinceLastCompaction, idleRemaining);
                    deferredClosedTabs = closedTabs;
                    deferredReclaimedSlots = reclaimedSlots;
                    deferredPreviewReleased = previewReleased;
                    deferredAllPreviewsClosed = allPreviewsClosed;
                }
                if (readiness.AllWindowsOccluded)
                    _trimWorkingSet(true);
                else if (allPreviewsClosed || previewReleased > 0 || closedTabs > 0 || reclaimedSlots > 0)
                    _trimNativeHeap();
                return false;
            }

            if (!CanRun()) return false;
            ExecuteCompaction(reclaimedSlots > 0 ? "pane-shrink" : previewReleased > 0 || allPreviewsClosed ? "preview-close" : "tab-close", before);
            if (readiness.AllWindowsOccluded)
                _trimWorkingSet(true);
            else
                _trimNativeHeap();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (requeue)
            {
                if (TryClaimDeferralSlot())
                    RequeuePendingPostClose(closedTabs, reclaimedSlots, largeDirLeft, previewReleased, allPreviewsClosed);
                else
                    ResetDeferralCount();
            }
            else if (deferredLargeDir > 0 || deferredClosedTabs > 0 || deferredReclaimedSlots > 0 || deferredPreviewReleased > 0 || deferredAllPreviewsClosed)
            {
                RequeuePendingPostClose(deferredClosedTabs, deferredReclaimedSlots, deferredLargeDir, deferredPreviewReleased, deferredAllPreviewsClosed, deferredDelay);
            }
            else
            {
                ResetDeferralCount();
            }
            Volatile.Write(ref _running, 0);
        }
    }

    internal async Task<bool> TryIdleCompactionAsync()
    {
        if (!CanRun()) return false;
        if (MainWindow.HasOccludedWindows)
            await RestoreUncoveredWindowsIfNeededAsync().ConfigureAwait(false);
        if (!CanRun() || !_isEnabled()) return false;
        if (Interlocked.Exchange(ref _running, 1) != 0) return false;
        try
        {
            var now = _utcNow();
            var before = _readMemory();
            var footprintOk = before.FootprintBytes is { } fp
                ? fp >= _idleFootprintThresholdBytes
                : before.HeapBytes >= _idleFootprintThresholdBytes;
            if (!footprintOk)
                return false;

            var canCompactManaged = before.FragmentedBytes >= _idleFragmentationThresholdBytes
                && now - LastCompactionUtc >= _idleCooldown;
            bool canTrimNative;
            bool canForegroundRelief;
            lock (_gate)
            {
                canTrimNative = now - _lastIdleNativeTrimUtc >= _idleCooldown;
                canForegroundRelief = _lastForegroundIdleReliefUtc == DateTime.MinValue
                    || now - _lastForegroundIdleReliefUtc >= DefaultForegroundIdleCooldown;
            }

            if (!canCompactManaged && !canTrimNative && !canForegroundRelief)
                return false;

            var readiness = await _readWindows().ConfigureAwait(false);
            if (!CanRun() || readiness.AnyWindowBusy)
                return false;

            if (!readiness.AllWindowsOccluded)
            {
                // Visible idle window: never run blocking compaction; only trim expired caches,
                // stale GPU scratch textures, and a non-blocking Gen2 pass after sustained inactivity.
                var sinceInput = now - new DateTime(Interlocked.Read(ref _lastUserActivityUtcTicks), DateTimeKind.Utc);
                if (!canForegroundRelief || sinceInput < DefaultForegroundIdleUserThreshold)
                    return false;

                lock (_gate) _lastForegroundIdleReliefUtc = now;
                await _trimCaches(false).ConfigureAwait(false);
                if (!CanRun()) return false;
                if (_usesDefaultTrim)
                {
                    try { await MemoryCacheMaintenance.PurgeGpuCachesAsync(full: false).ConfigureAwait(false); }
                    catch { }
                    if (!CanRun()) return false;
                }
                if (before.FragmentedBytes >= _idleFragmentationThresholdBytes && TryClaimNonBlockingGc(now))
                    _collectGc(false);
                _trimNativeHeap();
                return false;
            }

            if (!canCompactManaged && !canTrimNative)
                return false;

            await _releaseOccludedGraphics().ConfigureAwait(false);
            if (!CanRun()) return false;
            await _trimCaches(true).ConfigureAwait(false);
            if (!CanRun()) return false;

            if (canCompactManaged)
            {
                ExecuteCompaction("idle-occluded", before);
                _trimWorkingSet(true);
                lock (_gate) _lastIdleNativeTrimUtc = _utcNow();
                return true;
            }

            _trimWorkingSet(true);
            lock (_gate) _lastIdleNativeTrimUtc = _utcNow();
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private bool CanRun()
    {
        lock (_gate) return !_disposed && !_stopped;
    }

    private long EffectiveReclaimableBytes(MemoryPressureSnapshot snapshot)
    {
        var excess = snapshot.CommittedExcessBytes;
        lock (_gate)
        {
            // Committed headroom is normal. Only a large increase after a close
            // is actionable; periodic idle compaction requires actual fragmentation.
            _lastPostCompactCommittedExcessBytes = Math.Min(_lastPostCompactCommittedExcessBytes, excess);
            var delta = excess - _lastPostCompactCommittedExcessBytes;
            return snapshot.FragmentedBytes + (delta >= DefaultCommittedExcessFloorBytes ? delta : 0);
        }
    }

    private bool CanClaimNonBlockingGc(DateTime now)
    {
        lock (_gate)
            return _lastNonBlockingGcUtc == DateTime.MinValue || now - _lastNonBlockingGcUtc >= _nonBlockingGcCooldown;
    }

    private bool TryClaimNonBlockingGc(DateTime now)
    {
        lock (_gate)
        {
            if (_lastNonBlockingGcUtc != DateTime.MinValue && now - _lastNonBlockingGcUtc < _nonBlockingGcCooldown)
                return false;
            _lastNonBlockingGcUtc = now;
            return true;
        }
    }

    private bool TryClaimDeferralSlot()
    {
        lock (_gate)
        {
            if (_postCloseDeferralCount >= MaxPostCloseDeferrals)
                return false;
            _postCloseDeferralCount++;
            return true;
        }
    }

    private void ResetDeferralCount()
    {
        lock (_gate) _postCloseDeferralCount = 0;
    }

    private static TimeSpan ComputeDeferralDelay(TimeSpan cooldownRemaining, TimeSpan idleRemaining)
    {
        var delay = TimeSpan.FromMilliseconds(250);
        if (cooldownRemaining > delay) delay = cooldownRemaining;
        if (idleRemaining > delay) delay = idleRemaining;
        return delay;
    }

    private void RequeuePendingPostClose(int closedTabs, int reclaimedSlots, int largeDirLeft = 0,
        long previewReleased = 0, bool allPreviewsClosed = false, TimeSpan? delay = null)
    {
        lock (_gate)
        {
            if (_disposed || _stopped) return;
            _pendingClosedTabs += closedTabs;
            _pendingReclaimedSlots += reclaimedSlots;
            _pendingLargeDirLeft = Math.Max(_pendingLargeDirLeft, largeDirLeft);
            _pendingPreviewReleasedBytes += Math.Max(0, previewReleased);
            if (allPreviewsClosed) _pendingAllPreviewsClosed = true;
            SchedulePostCloseTimerLocked(delay);
        }
    }

    private void ReschedulePostCloseIfPending()
    {
        lock (_gate)
        {
            if (_disposed || _stopped || (_pendingClosedTabs == 0 && _pendingReclaimedSlots == 0 && _pendingLargeDirLeft == 0
                && _pendingPreviewReleasedBytes == 0 && !_pendingAllPreviewsClosed))
                return;
            SchedulePostCloseTimerLocked();
        }
    }

    private void SchedulePostCloseTimerLocked(TimeSpan? delay = null)
    {
        var due = delay ?? _postCloseDebounce;
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (_postCloseTimer == null)
            _postCloseTimer = CreateSuppressedTimer(_ => _ = RunPostCloseReclamationAsync(), due, Timeout.InfiniteTimeSpan);
        else
            _postCloseTimer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void ExecuteCompaction(string trigger, MemoryPressureSnapshot before, bool drainFinalizers = false)
    {
        var sw = Stopwatch.StartNew();
        _collectGc(true);
        if (drainFinalizers)
        {
            GC.WaitForPendingFinalizers();
            _collectGc(true);
        }
        sw.Stop();
        var compactedAt = _utcNow();
        var after = _readMemory();
        lock (_gate)
        {
            _lastCompactionUtc = compactedAt;
            _lastNonBlockingGcUtc = compactedAt;
            _postCloseDeferralCount = 0;
            _lastPostCompactCommittedExcessBytes = after.CommittedExcessBytes;
        }

        if (MemoryDiagnostics.IsEnabled)
        {
            MemoryDiagnostics.Record("memory.compact", new MemoryCompactReport(
                trigger,
                before.FootprintBytes,
                after.FootprintBytes,
                before.HeapBytes,
                after.HeapBytes,
                before.FragmentedBytes,
                after.FragmentedBytes,
                sw.Elapsed.TotalMilliseconds));
        }
    }

    private static bool ReadIsEnabledFromSettings()
    {
        try
        {
            return App.Services?.GetService<ISettingsService>()?.Get(EnabledSettingKey, true) ?? true;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    private static MemoryPressureSnapshot ReadProcessMemory()
    {
        var gc = GC.GetGCMemoryInfo();
        return new MemoryPressureSnapshot(
            MemoryDiagnostics.ReadPhysicalFootprint(),
            gc.HeapSizeBytes,
            gc.FragmentedBytes,
            gc.TotalCommittedBytes);
    }

    private static async Task<WindowCompactionReadiness> ReadWindowReadinessAsync()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return new WindowCompactionReadiness(false, false);

        return await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var mainWindows = desktop.Windows.OfType<MainWindow>().ToArray();
            if (mainWindows.Length == 0)
                return new WindowCompactionReadiness(true, false);

            var allOccluded = true;
            var anyBusy = false;
            foreach (var window in mainWindows)
            {
                if (!MacWindowOcclusion.IsWindowOccluded(window))
                {
                    allOccluded = false;
                    window.RestoreVisibleGraphicsIfNeeded();
                }
                if (window.IsBusyForMemoryCompaction)
                    anyBusy = true;
            }
            return new WindowCompactionReadiness(allOccluded, anyBusy);
        }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
    }

    private static async Task RestoreUncoveredWindowsIfNeededAsync()
    {
        try
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var window in desktop.Windows.OfType<MainWindow>())
                {
                    if (!MacWindowOcclusion.IsWindowOccluded(window))
                        window.RestoreVisibleGraphicsIfNeeded();
                }
            }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
        }
        catch { }
    }

    private static async Task TrimProcessCachesAsync(bool aggressive)
    {
        Avalonia.Rendering.Composition.Compositor? compositor = null;
        try
        {
            if (Application.Current != null)
            {
                DateTime? cutoff = aggressive ? DateTime.UtcNow.AddMinutes(1) : null;
                compositor = await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    MemoryCacheMaintenance.TrimRegisteredCaches(cutoff);
                    return aggressive ? MemoryCacheMaintenance.ResolveCompositor() : null;
                }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
            }
        }
        catch { }

        if (aggressive)
        {
            try { await MemoryCacheMaintenance.PurgeGpuCachesAsync(full: true, compositor).ConfigureAwait(false); }
            catch { }
        }
    }

    private static async Task ReleaseOccludedWindowGraphicsAsync()
    {
        try
        {
            if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
                return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                foreach (var window in desktop.Windows.OfType<MainWindow>())
                {
                    if (MacWindowOcclusion.IsWindowOccluded(window))
                        window.ReleaseHiddenGraphicsCaches();
                }
            }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
        }
        catch { }
    }

    private static void RunGcCollection(bool compacting)
    {
        if (compacting)
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        else
        {
            // Use Forced (non-blocking background Gen2) so .NET actually sweeps dead Gen2/LOH
            // instead of skipping reclamation on machines with large amounts of free RAM.
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
        }
    }

    private static Timer CreateSuppressedTimer(TimerCallback callback, TimeSpan dueTime, TimeSpan period)
    {
        if (ExecutionContext.IsFlowSuppressed())
            return new Timer(callback, null, dueTime, period);
        using (ExecutionContext.SuppressFlow())
            return new Timer(callback, null, dueTime, period);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _stopped = true;
            _pollTimer?.Dispose();
            _pollTimer = null;
            _postCloseTimer?.Dispose();
            _postCloseTimer = null;
            _pendingClosedTabs = 0;
            _pendingReclaimedSlots = 0;
            _pendingLargeDirLeft = 0;
            _pendingPreviewReleasedBytes = 0;
            _pendingAllPreviewsClosed = false;
            _postCloseDeferralCount = 0;
        }
    }
}
