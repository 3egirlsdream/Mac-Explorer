using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "StartupUpdate")]
public sealed class AppUpdateMonitorTests
{
    [Fact]
    public void DefaultCheckIntervalIsEightHours()
    {
        Assert.Equal(TimeSpan.FromHours(8), AppUpdateMonitor.DefaultCheckInterval);
    }

    [Fact]
    public async Task SilentLoopChecksAfterInitialDelayAndRepeatsEveryInterval()
    {
        var recordedDelays = new List<TimeSpan>();
        var checkCount = 0;
        var discovered = new List<string>();
        var changed = new List<string?>();
        using var cts = new CancellationTokenSource();

        var monitor = new AppUpdateMonitor(
            checkAsync: _ =>
            {
                checkCount++;
                return checkCount switch
                {
                    1 => Task.FromResult<VersionInfo?>(new VersionInfo { Version = "2.1.0", Memo = "v2.1.0" }),
                    2 => Task.FromResult<VersionInfo?>(new VersionInfo { Version = "2.1.0", Memo = "v2.1.0" }),
                    3 => Task.FromException<VersionInfo?>(new HttpRequestException("offline")),
                    4 => Task.FromResult<VersionInfo?>(new VersionInfo { Version = "2.2.0", Memo = "v2.2.0" }),
                    _ => Task.FromResult<VersionInfo?>(null)
                };
            },
            initialDelay: TimeSpan.FromSeconds(10),
            checkInterval: TimeSpan.FromHours(8),
            delayAsync: (delay, ct) =>
            {
                recordedDelays.Add(delay);
                if (checkCount >= 5)
                {
                    cts.Cancel();
                    return Task.FromCanceled(cts.Token);
                }
                return Task.CompletedTask;
            });

        monitor.NewUpdateDiscovered += v => discovered.Add(v.Version);
        monitor.AvailableUpdateChanged += v => changed.Add(v?.Version);

        await monitor.StartAsync(cts.Token);

        Assert.Equal(5, checkCount);
        Assert.Equal(TimeSpan.FromSeconds(10), recordedDelays[0]);
        Assert.All(recordedDelays.Skip(1), delay => Assert.Equal(TimeSpan.FromHours(8), delay));
        // Same version on check #2 must not re-fire discovery; failure on #3 keeps state; #4 discovers newer version; #5 clears.
        Assert.Equal(["2.1.0", "2.2.0"], discovered);
        Assert.Equal(["2.1.0", "2.2.0", null], changed);
        Assert.Null(monitor.AvailableUpdate);
    }

    [Fact]
    public void ManualReportAndClearSynchronizeAvailableUpdate()
    {
        var monitor = new AppUpdateMonitor(_ => Task.FromResult<VersionInfo?>(null));
        var events = new List<string?>();
        monitor.AvailableUpdateChanged += v => events.Add(v?.Version);

        monitor.ReportAvailableUpdate(new VersionInfo { Version = "3.0.0" });
        Assert.Equal("3.0.0", monitor.AvailableUpdate?.Version);

        monitor.ReportAvailableUpdate(new VersionInfo { Version = "3.0.0" });
        monitor.ClearAvailableUpdate();
        Assert.Null(monitor.AvailableUpdate);
        Assert.Equal(["3.0.0", null], events);
    }

    [Fact]
    public async Task SilentManualReportUpdatesAvailabilityWithoutDuplicateDiscoveryToast()
    {
        var discovered = new List<string>();
        var changed = new List<string?>();
        VersionInfo? nextCheck = new() { Version = "3.1.0", Memo = "v3.1.0" };
        var monitor = new AppUpdateMonitor(_ => Task.FromResult(nextCheck));
        monitor.NewUpdateDiscovered += v => discovered.Add(v.Version);
        monitor.AvailableUpdateChanged += v => changed.Add(v?.Version);

        monitor.ReportAvailableUpdate(new VersionInfo { Version = "3.1.0", Memo = "v3.1.0" }, notify: false);
        Assert.Equal("3.1.0", monitor.AvailableUpdate?.Version);
        Assert.Empty(discovered);
        Assert.Equal(["3.1.0"], changed);

        // Background check seeing the same version does not fire a delayed redundant toast.
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        Assert.Empty(discovered);

        // A newer version discovered in the background still notifies.
        nextCheck = new VersionInfo { Version = "3.2.0", Memo = "v3.2.0" };
        await monitor.CheckOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["3.2.0"], discovered);
        Assert.Equal(["3.1.0", "3.2.0"], changed);
    }
}
