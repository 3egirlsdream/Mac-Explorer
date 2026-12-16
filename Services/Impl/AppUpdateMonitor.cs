using MacExplorer.Models;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

internal sealed class AppUpdateMonitor
{
    internal static readonly TimeSpan DefaultInitialDelay = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(8);

    private readonly Func<CancellationToken, Task<VersionInfo?>> _checkAsync;
    private readonly TimeSpan _initialDelay;
    private readonly TimeSpan _checkInterval;
    private readonly ILogger<AppUpdateMonitor>? _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _sync = new();

    private VersionInfo? _availableUpdate;
    private string? _lastNotifiedVersion;
    private bool _started;

    public AppUpdateMonitor(
        Func<CancellationToken, Task<VersionInfo?>> checkAsync,
        TimeSpan? initialDelay = null,
        TimeSpan? checkInterval = null,
        ILogger<AppUpdateMonitor>? logger = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _checkAsync = checkAsync ?? throw new ArgumentNullException(nameof(checkAsync));
        _initialDelay = initialDelay ?? DefaultInitialDelay;
        _checkInterval = checkInterval ?? DefaultCheckInterval;
        _logger = logger;
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public VersionInfo? AvailableUpdate
    {
        get
        {
            lock (_sync)
                return _availableUpdate;
        }
    }

    public event Action<VersionInfo?>? AvailableUpdateChanged;
    public event Action<VersionInfo>? NewUpdateDiscovered;

    public Task StartAsync(CancellationToken ct)
    {
        lock (_sync)
        {
            if (_started)
                return Task.CompletedTask;
            _started = true;
        }

        return RunLoopAsync(ct);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_initialDelay > TimeSpan.Zero)
                await _delayAsync(_initialDelay, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                await CheckOnceAsync(ct).ConfigureAwait(false);
                await _delayAsync(_checkInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    internal async Task<VersionInfo?> CheckOnceAsync(CancellationToken ct)
    {
        try
        {
            var version = await _checkAsync(ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return null;

            if (version != null && !string.IsNullOrWhiteSpace(version.Version))
                ReportAvailableUpdate(version);
            else
                ClearAvailableUpdate();

            return version;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Silent background update check failed");
            return null;
        }
    }

    internal void ReportAvailableUpdate(VersionInfo version, bool notify = true)
    {
        if (string.IsNullOrWhiteSpace(version.Version))
            return;

        bool changed;
        var discovered = false;
        lock (_sync)
        {
            changed = _availableUpdate == null
                || !string.Equals(_availableUpdate.Version, version.Version, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(_availableUpdate.Memo, version.Memo, StringComparison.Ordinal)
                || !string.Equals(_availableUpdate.Path, version.Path, StringComparison.Ordinal);
            _availableUpdate = version;

            if (IsNewerThanNotified(version.Version, _lastNotifiedVersion))
            {
                _lastNotifiedVersion = version.Version;
                discovered = notify;
            }
        }

        if (changed)
            AvailableUpdateChanged?.Invoke(version);
        if (discovered)
            NewUpdateDiscovered?.Invoke(version);
    }

    internal void ClearAvailableUpdate()
    {
        lock (_sync)
        {
            if (_availableUpdate == null)
                return;
            _availableUpdate = null;
            _lastNotifiedVersion = null;
        }

        AvailableUpdateChanged?.Invoke(null);
    }

    private static bool IsNewerThanNotified(string candidate, string? notified)
    {
        if (string.IsNullOrWhiteSpace(notified))
            return true;
        if (string.Equals(candidate, notified, StringComparison.OrdinalIgnoreCase))
            return false;
        if (AppUpdateService.TryParseVersion(candidate, out var candidateVersion)
            && AppUpdateService.TryParseVersion(notified, out var notifiedVersion))
            return candidateVersion > notifiedVersion;
        return true;
    }
}
