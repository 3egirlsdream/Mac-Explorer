using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SettingsUpdateOptionalParityTests
{
    // ==================== UPDATER PARITY TESTS ====================

    [Fact]
    public async Task Website_NoUpdate_ShowsCurrentVersionHistoryChangelog_AndNeverInstalls()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var memo = "完整当前版本更新内容\n\n  - 保留全部正文\n" + new string('长', 400);
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            Details = new VersionInfo
            {
                Version = "2.0.54",
                DateTime = "2026-12-20",
                History =
                [
                    new VersionInfo { Version = "2.0.54", DateTime = "2026-12-20", Memo = memo }
                ]
            }
        };
        var view = CreateView(settings, loc, updater: updater);

        await view.HandleUpdateActionForTestAsync();

        Assert.Equal(1, updater.GetDetailsCalls);
        Assert.Equal(0, updater.InstallCalls);

        var page = view.BuildAboutPageForTest();
        var btn = FindByRole<Div>(page, "update-action-button");
        Assert.Equal("检查更新", btn.Attributes["data-label"]);
        Assert.NotNull(btn.OnClick);
        Assert.Equal("当前已是最新版本", FindByRole<Span>(page, "update-status").Attributes["data-text"]);
        Assert.Null(TryFindByRole<Div>(page, "update-progress"));

        var title = FindByRole<Span>(page, "update-changelog-title").Attributes["data-text"];
        var body = FindByRole<Span>(page, "update-changelog-body").Attributes["data-text"];
        Assert.Contains("2.0.54", title);
        Assert.Contains("（当前版本）", body);
        Assert.Contains(memo, body);
    }

    [Fact]
    public async Task Website_AvailableUpdate_RequiresExplicitInstall_ReportsProgress_AndBlocksRepeat()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var installGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<(double Progress, string Status)>? capturedProgress = null;
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            Details = new VersionInfo
            {
                Version = "2.1.0",
                Path = "https://example.invalid/update-2.1.0.zip",
                Memo = "新增功能与修复"
            },
            DownloadAndInstallHandler = async (version, progress, ct) =>
            {
                capturedProgress = progress;
                await installGate.Task.WaitAsync(ct);
            }
        };
        var view = CreateView(settings, loc, updater: updater);

        // Step 1: check discovers update without starting download
        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, updater.GetDetailsCalls);
        Assert.Equal(0, updater.InstallCalls);

        var availablePage = view.BuildAboutPageForTest();
        var installBtn = FindByRole<Div>(availablePage, "update-action-button");
        Assert.Equal("立即更新", installBtn.Attributes["data-label"]);
        Assert.NotNull(installBtn.OnClick);
        Assert.Contains("2.1.0", FindByRole<Span>(availablePage, "update-status").Attributes["data-text"]);
        Assert.Equal("新增功能与修复", FindByRole<Span>(availablePage, "update-changelog-body").Attributes["data-text"]);

        // Step 2: explicit install starts DownloadAndInstallAsync and blocks duplicate clicks
        var inFlight = view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, updater.InstallCalls);
        Assert.Equal("2.1.0", updater.LastInstalledVersion?.Version);

        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, updater.InstallCalls);

        var busyPage = view.BuildAboutPageForTest();
        Assert.Null(TryFindByRole<Div>(busyPage, "update-action-button"));
        Assert.NotNull(TryFindByRole<Div>(busyPage, "update-progress"));

        // Progress updates download percent, transitions to installing, and never regresses
        Assert.NotNull(capturedProgress);
        capturedProgress!.Report((42.4, "下载中 4.2 / 10.0 MB"));
        var dlPage = view.BuildAboutPageForTest();
        Assert.Equal("下载中 4.2 / 10.0 MB", FindByRole<Span>(dlPage, "update-status").Attributes["data-text"]);
        var dlProgress = FindByRole<Div>(dlPage, "update-progress");
        Assert.Equal("false", dlProgress.Attributes["data-indeterminate"]);
        Assert.Equal("42.4", dlProgress.Attributes["data-value"]);

        capturedProgress.Report((100, "正在校验更新包..."));
        var installPage = view.BuildAboutPageForTest();
        Assert.Equal("正在校验更新包...", FindByRole<Span>(installPage, "update-status").Attributes["data-text"]);
        Assert.Equal("true", FindByRole<Div>(installPage, "update-progress").Attributes["data-indeterminate"]);

        capturedProgress.Report((60, "下载中 6.0 / 10.0 MB"));
        var stillInstallPage = view.BuildAboutPageForTest();
        Assert.Equal("正在校验更新包...", FindByRole<Span>(stillInstallPage, "update-status").Attributes["data-text"]);

        installGate.SetResult();
        await inFlight;
    }

    [Fact]
    public async Task Website_InstallFailure_IgnoresLateProgress_AndAllowsRetry()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        IProgress<(double Progress, string Status)>? lateProgress = null;
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54"
        };
        updater.DownloadAndInstallHandler = (version, progress, ct) =>
        {
            lateProgress = progress;
            if (updater.InstallCalls == 1)
            {
                progress?.Report((100, "正在校验更新包..."));
                return Task.FromException(new InvalidOperationException("模拟签名校验失败"));
            }
            return Task.CompletedTask;
        };
        var view = CreateView(settings, loc, updater: updater);
        view.ShowAvailableUpdate(new VersionInfo
        {
            Version = "2.1.0",
            Path = "https://example.invalid/update.zip",
            Memo = "修复列表"
        });

        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, updater.InstallCalls);

        // Late callback after failure must not overwrite Error state or retry button
        lateProgress?.Report((100, "正在重启应用..."));

        var errPage = view.BuildAboutPageForTest();
        var retryBtn = FindByRole<Div>(errPage, "update-action-button");
        Assert.Equal("重试更新", retryBtn.Attributes["data-label"]);
        Assert.NotNull(retryBtn.OnClick);
        Assert.Contains("模拟签名校验失败", FindByRole<Span>(errPage, "update-status").Attributes["data-text"]);
        Assert.Null(TryFindByRole<Div>(errPage, "update-progress"));

        // Retry invokes DownloadAndInstallAsync again
        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(2, updater.InstallCalls);
    }

    [Fact]
    public async Task Website_UnmountCancelsInstallLifecycle_AndSafelyIgnoresLateCallback()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedCt = default;
        IProgress<(double Progress, string Status)>? capturedProgress = null;
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            DownloadAndInstallHandler = async (version, progress, ct) =>
            {
                capturedCt = ct;
                capturedProgress = progress;
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        var view = CreateView(settings, loc, updater: updater);
        view.ShowAvailableUpdate(new VersionInfo { Version = "2.1.0", Path = "https://example.invalid/update.zip" });

        var inFlight = view.HandleUpdateActionForTestAsync();
        await started.Task;
        Assert.False(capturedCt.IsCancellationRequested);

        view.UnmountForTest();
        Assert.True(capturedCt.IsCancellationRequested);
        await inFlight;

        // Off-UI late callback after unmount must not throw or flip to Error
        await Task.Run(() => capturedProgress?.Report((88, "下载中 8.8 / 10.0 MB")));
        var page = view.BuildAboutPageForTest();
        var status = TryFindByRole<Span>(page, "update-status")?.Attributes["data-text"] ?? "";
        Assert.DoesNotContain("下载中 8.8", status);
        Assert.DoesNotContain("更新失败", status);
    }

    [Fact]
    public async Task AppStore_OpensVerifiedUpdatePageUriViaLauncher_AndNeverDownloads()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var storeUri = new Uri("macappstore://itunes.apple.com/app/id6820338798?mt=12");
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            UpdatePageUri = storeUri,
            Details = new VersionInfo { Version = "2.1.0", Memo = "商店更新日志" }
        };
        var launchGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launchCalls = 0;
        Uri? lastLaunched = null;
        var view = CreateView(settings, loc, updater: updater);
        view.LaunchUriOverride = uri =>
        {
            launchCalls++;
            lastLaunched = uri;
            return launchGate.Task;
        };

        // Check discovers update, does not open launcher or download
        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(0, launchCalls);
        Assert.Equal(0, updater.InstallCalls);
        var foundPage = view.BuildAboutPageForTest();
        Assert.Equal("前往 App Store", FindByRole<Div>(foundPage, "update-action-button").Attributes["data-label"]);

        // Explicit click opens verified store URI and blocks repeat clicks while opening
        var opening = view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, launchCalls);
        Assert.Equal(storeUri, lastLaunched);
        var openingPage = view.BuildAboutPageForTest();
        var openingBtn = FindByRole<Div>(openingPage, "update-action-button");
        Assert.Null(openingBtn.OnClick);
        Assert.Equal(loc["updates.store_opening"], openingBtn.Attributes["data-label"]);

        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(1, launchCalls);

        launchGate.SetResult(true);
        await opening;

        var openedPage = view.BuildAboutPageForTest();
        Assert.Equal(loc["updates.store_opened"], FindByRole<Span>(openedPage, "update-status").Attributes["data-text"]);
        Assert.NotNull(FindByRole<Div>(openedPage, "update-action-button").OnClick);
        Assert.Null(TryFindByRole<Div>(openedPage, "update-progress"));
        Assert.Equal(0, updater.InstallCalls);

        // Launcher failure transitions to retryable error without downloading
        view.LaunchUriOverride = uri =>
        {
            launchCalls++;
            lastLaunched = uri;
            return Task.FromResult(false);
        };
        await view.HandleUpdateActionForTestAsync();
        Assert.Equal(2, launchCalls);
        Assert.Equal(0, updater.InstallCalls);
        var failedPage = view.BuildAboutPageForTest();
        Assert.Equal(loc["updates.store_open_failed"], FindByRole<Span>(failedPage, "update-status").Attributes["data-text"]);
        Assert.Equal(loc["updates.open_store"], FindByRole<Div>(failedPage, "update-action-button").Attributes["data-label"]);
        Assert.NotNull(FindByRole<Div>(failedPage, "update-action-button").OnClick);
    }

    [Theory]
    [InlineData("file:///Applications/Calculator.app")]
    [InlineData("http://example.invalid/store")]
    [InlineData("javascript:alert(1)")]
    public async Task AppStore_RejectsUnverifiedUpdatePageUri_WithoutCallingLauncherOrInstall(string rawUri)
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            UpdatePageUri = new Uri(rawUri),
            Details = new VersionInfo { Version = "2.1.0", Memo = "商店更新" }
        };
        var launchCalls = 0;
        var view = CreateView(settings, loc, updater: updater);
        view.LaunchUriOverride = _ =>
        {
            launchCalls++;
            return Task.FromResult(true);
        };
        view.ShowAvailableUpdate(updater.Details);

        await view.HandleUpdateActionForTestAsync();

        Assert.Equal(0, launchCalls);
        Assert.Equal(0, updater.InstallCalls);
        var page = view.BuildAboutPageForTest();
        Assert.Equal(loc["updates.store_open_failed"], FindByRole<Span>(page, "update-status").Attributes["data-text"]);
    }

    [Fact]
    public async Task Website_RenderedCheckButton_MonitorReportsAvailableLater_OldClickOnlyChecksAndNeverInstalls()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var available = new VersionInfo
        {
            Version = "2.1.0",
            Path = "https://example.invalid/update-2.1.0.zip",
            Memo = "后台监控发现的新版本"
        };
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            Details = available
        };
        var monitor = new AppUpdateMonitor(_ => Task.FromResult<VersionInfo?>(null));
        var view = CreateView(settings, loc, updater: updater, monitor: monitor);

        // Build About page while idle -> button renders CHECK action
        var oldPage = view.BuildAboutPageForTest();
        var oldCheckBtn = FindByRole<Div>(oldPage, "update-action-button");
        Assert.Equal("检查更新", oldCheckBtn.Attributes["data-label"]);
        Assert.Equal("Check", oldCheckBtn.Attributes["data-action"]);
        Assert.NotNull(oldCheckBtn.OnClick);

        // Background monitor discovers update AFTER old CHECK button node was rendered
        monitor.ReportAvailableUpdate(available, notify: false);

        // Clicking the old CHECK button MUST only check, NEVER silently install
        oldCheckBtn.OnClick!(null!);
        await view.WaitLastUpdateActionForTestAsync();

        Assert.Equal(1, updater.GetDetailsCalls);
        Assert.Equal(0, updater.InstallCalls);

        var updatedPage = view.BuildAboutPageForTest();
        var installBtn = FindByRole<Div>(updatedPage, "update-action-button");
        Assert.Equal("立即更新", installBtn.Attributes["data-label"]);
        Assert.Equal("Install", installBtn.Attributes["data-action"]);
        Assert.Equal("2.1.0", installBtn.Attributes["data-version"]);
    }

    [Fact]
    public async Task Website_RenderedInstallButton_MonitorChangesVersion_OldClickRefreshesAndRequiresNewClick()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var v210 = new VersionInfo
        {
            Version = "2.1.0",
            Path = "https://example.invalid/update-2.1.0.zip",
            Memo = "2.1.0 说明"
        };
        var v220 = new VersionInfo
        {
            Version = "2.2.0",
            Path = "https://example.invalid/update-2.2.0.zip",
            Memo = "2.2.0 最新说明"
        };
        var updater = new FakeAppUpdateService { CurrentVersion = "2.0.54" };
        var monitor = new AppUpdateMonitor(_ => Task.FromResult<VersionInfo?>(null));
        monitor.ReportAvailableUpdate(v210, notify: false);
        var view = CreateView(settings, loc, updater: updater, monitor: monitor);

        var page1 = view.BuildAboutPageForTest();
        var staleInstallBtn = FindByRole<Div>(page1, "update-action-button");
        Assert.Equal("Install", staleInstallBtn.Attributes["data-action"]);
        Assert.Equal("2.1.0", staleInstallBtn.Attributes["data-version"]);

        // Background monitor advances available update to 2.2.0 before click
        monitor.ReportAvailableUpdate(v220, notify: false);

        // Stale click must NOT install 2.1.0 or 2.2.0; instead refresh info and require new click
        staleInstallBtn.OnClick!(null!);
        await view.WaitLastUpdateActionForTestAsync();
        Assert.Equal(0, updater.InstallCalls);

        var page2 = view.BuildAboutPageForTest();
        Assert.Contains("2.2.0", FindByRole<Span>(page2, "update-status").Attributes["data-text"]);
        Assert.Equal("2.2.0 最新说明", FindByRole<Span>(page2, "update-changelog-body").Attributes["data-text"]);
        var freshInstallBtn = FindByRole<Div>(page2, "update-action-button");
        Assert.Equal("2.2.0", freshInstallBtn.Attributes["data-version"]);

        // Explicit click on updated button installs 2.2.0
        freshInstallBtn.OnClick!(null!);
        await view.WaitLastUpdateActionForTestAsync();
        Assert.Equal(1, updater.InstallCalls);
        Assert.Equal("2.2.0", updater.LastInstalledVersion?.Version);
    }

    [Fact]
    public async Task Update_CrossWindowGate_OwnerUnmountKeepsGateUntilServiceReturns_ThenSecondCanStart()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstService = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken firstCt = default;
        var updater = new FakeAppUpdateService { CurrentVersion = "2.0.54" };
        updater.DownloadAndInstallHandler = async (version, progress, ct) =>
        {
            if (updater.InstallCalls == 1)
            {
                firstCt = ct;
                started.TrySetResult();
                // Simulate cleanup/unwinding that finishes only when service actually returns
                await releaseFirstService.Task;
                ct.ThrowIfCancellationRequested();
            }
        };

        var version = new VersionInfo { Version = "2.1.0", Path = "https://example.invalid/update-2.1.0.zip" };
        var view1 = CreateView(settings, loc, updater: updater);
        var view2 = CreateView(settings, loc, updater: updater);
        view1.ShowAvailableUpdate(version);
        view2.ShowAvailableUpdate(version);

        // Render view2 button before view1 starts so we also exercise stale-enabled click path
        var view2PreBusyBtn = FindByRole<Div>(view2.BuildAboutPageForTest(), "update-action-button");
        Assert.NotNull(view2PreBusyBtn.OnClick);

        var inFlight1 = view1.HandleUpdateActionForTestAsync();
        try
        {
            await started.Task;
            Assert.Equal(1, updater.InstallCalls);

            // Second view cannot start while first view is active
            Assert.Null(FindByRole<Div>(view2.BuildAboutPageForTest(), "update-action-button").OnClick);
            view2PreBusyBtn.OnClick!(null!);
            await view2.WaitLastUpdateActionForTestAsync();
            Assert.Equal(1, updater.InstallCalls);

            // Owner view unmounts mid-operation -> token cancelled, but service has NOT returned yet
            view1.UnmountForTest();
            Assert.True(firstCt.IsCancellationRequested);

            // Gate MUST remain held until old service call actually returns
            Assert.Null(FindByRole<Div>(view2.BuildAboutPageForTest(), "update-action-button").OnClick);
            await view2.HandleUpdateActionForTestAsync();
            Assert.Equal(1, updater.InstallCalls);
        }
        finally
        {
            releaseFirstService.TrySetResult();
            await inFlight1;
        }

        // Once old service returns, gate is released and second view can start cleanly
        var view2ReadyBtn = FindByRole<Div>(view2.BuildAboutPageForTest(), "update-action-button");
        Assert.NotNull(view2ReadyBtn.OnClick);
        view2ReadyBtn.OnClick!(null!);
        await view2.WaitLastUpdateActionForTestAsync();
        Assert.Equal(2, updater.InstallCalls);
    }

    [Fact]
    public async Task Update_CancelRemountAndSuccessHandoff_NeverStuck()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updater = new FakeAppUpdateService { CurrentVersion = "2.0.54" };
        updater.DownloadAndInstallHandler = async (version, progress, ct) =>
        {
            if (updater.InstallCalls == 1)
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            // Second call returns normally without exiting process
            progress?.Report((100, "正在校验更新包..."));
        };

        var view = CreateView(settings, loc, updater: updater);
        view.ShowAvailableUpdate(new VersionInfo { Version = "2.1.0", Path = "https://example.invalid/update-2.1.0.zip" });

        // Cancel via unmount mid-install, then remount
        var firstInstall = view.HandleUpdateActionForTestAsync();
        await started.Task;
        view.UnmountForTest();
        await firstInstall;
        view.RemountForTest();

        var remountedPage = view.BuildAboutPageForTest();
        var remountedBtn = FindByRole<Div>(remountedPage, "update-action-button");
        Assert.Equal("立即更新", remountedBtn.Attributes["data-label"]);
        Assert.NotNull(remountedBtn.OnClick);
        Assert.Null(TryFindByRole<Div>(remountedPage, "update-progress"));
        Assert.Contains("2.1.0", FindByRole<Span>(remountedPage, "update-status").Attributes["data-text"]);

        // Second install returns normally -> settles cleanly into handoff state instead of stuck Installing
        remountedBtn.OnClick!(null!);
        await view.WaitLastUpdateActionForTestAsync();
        Assert.Equal(2, updater.InstallCalls);

        var handoffPage = view.BuildAboutPageForTest();
        Assert.Null(TryFindByRole<Div>(handoffPage, "update-progress"));
        Assert.Contains("重启", FindByRole<Span>(handoffPage, "update-status").Attributes["data-text"]);
        Assert.NotNull(FindByRole<Div>(handoffPage, "update-action-button").OnClick);
    }

    [Fact]
    public async Task About_ReviewButton_UsesAppleReviewPageUriViaCheckedLauncher_AndNeverExposesArbitraryUri()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var updater = new FakeAppUpdateService
        {
            CurrentVersion = "2.0.54",
            UpdatePageUri = new Uri("https://malicious.example.invalid/not-review")
        };
        var launched = new List<Uri>();
        var view = CreateView(settings, loc, updater: updater);
        view.IsAppStoreChannelOverride = () => true;
        view.LaunchUriOverride = uri =>
        {
            launched.Add(uri);
            return Task.FromResult(true);
        };

        var storePage = view.BuildAboutPageForTest();
        var storeReviewBtn = FindByRole<Div>(storePage, "about-review-button");
        Assert.Equal(loc["settings.review.store"], storeReviewBtn.Attributes["data-label"]);
        Assert.NotNull(storeReviewBtn.OnClick);

        storeReviewBtn.OnClick!(null!);
        await view.WaitLastReviewActionForTestAsync();
        Assert.Single(launched);
        Assert.Equal(AppStoreUpdateService.ReviewPageUri, launched[0]);

        // Website channel launches fixed GitHub repository URI via the same checked launcher
        view.IsAppStoreChannelOverride = () => false;
        var websitePage = view.BuildAboutPageForTest();
        var ghBtn = FindByRole<Div>(websitePage, "about-review-button");
        Assert.Equal(loc["settings.review.github"], ghBtn.Attributes["data-label"]);
        ghBtn.OnClick!(null!);
        await view.WaitLastReviewActionForTestAsync();
        Assert.Equal(2, launched.Count);
        Assert.Equal(new Uri(IssueReportService.GitHubRepoUrl), launched[1]);
    }

    // ==================== WINDOWS OPTIONAL COMPONENTS PARITY TESTS ====================

    [Fact]
    public void OptionalComponents_PlatformAndCapabilityGating()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var view = CreateView(settings, loc);
        view.OptionalComponentGetStatusOverride = id => new OptionalComponentStatus(id, false, false, "/virtual/" + id, null, 0);

        // Non-Windows hides entire section
        view.IsWindowsPlatformOverride = () => false;
        view.IsAiSupportedOverride = () => true;
        Assert.Null(TryFindByRole<Div>(view.BuildGeneralPageForTest(), "windows-optional-components"));

        // Windows without AI capability shows FFmpeg only
        view.IsWindowsPlatformOverride = () => true;
        view.IsAiSupportedOverride = () => false;
        var winNoAi = view.BuildGeneralPageForTest();
        Assert.NotNull(TryFindByRole<Div>(winNoAi, "windows-optional-components"));
        Assert.NotNull(TryFindByRole<Div>(winNoAi, "optional-ffmpeg-row"));
        Assert.Null(TryFindByRole<Div>(winNoAi, "optional-onnx-row"));

        // Windows with AI capability shows both FFmpeg and ONNX DirectML
        view.IsAiSupportedOverride = () => true;
        var winWithAi = view.BuildGeneralPageForTest();
        Assert.NotNull(TryFindByRole<Div>(winWithAi, "optional-ffmpeg-row"));
        Assert.NotNull(TryFindByRole<Div>(winWithAi, "optional-onnx-row"));
    }

    [Fact]
    public async Task OptionalComponents_DownloadReinstallRemove_ProgressAndPerIdBusy()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var statuses = new Dictionary<OptionalComponentId, OptionalComponentStatus>
        {
            [OptionalComponentId.Ffmpeg] = new(OptionalComponentId.Ffmpeg, false, false, "/virtual/ffmpeg", null, 0),
            [OptionalComponentId.OnnxAiModels] = new(OptionalComponentId.OnnxAiModels, true, false, "/virtual/onnx", "/virtual/onnx", 2_500_000)
        };
        var ffmpegGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IProgress<double>? ffmpegProgress = null;
        var ffmpegInstalls = 0;
        var onnxRemoves = 0;
        var ffmpegRemoves = 0;

        var view = CreateView(settings, loc);
        view.IsWindowsPlatformOverride = () => true;
        view.IsAiSupportedOverride = () => true;
        view.OptionalComponentGetStatusOverride = id => statuses[id];
        view.OptionalComponentInstallOverride = async (id, progress, ct) =>
        {
            if (id == OptionalComponentId.Ffmpeg)
            {
                ffmpegInstalls++;
                ffmpegProgress = progress;
                if (ffmpegInstalls == 1)
                    await ffmpegGate.Task.WaitAsync(ct);
                statuses[id] = new(id, true, false, "/virtual/ffmpeg", "/virtual/ffmpeg/ffmpeg.exe", 10 * 1024 * 1024);
            }
        };
        view.OptionalComponentRemoveOverride = id =>
        {
            if (id == OptionalComponentId.OnnxAiModels) onnxRemoves++;
            if (id == OptionalComponentId.Ffmpeg) ffmpegRemoves++;
            statuses[id] = new(id, false, false, "/virtual/" + id, null, 0);
        };

        // Initial render reflects GetStatus for both rows
        var initialPage = view.BuildGeneralPageForTest();
        Assert.Equal("下载", FindByRole<Div>(initialPage, "optional-ffmpeg-download").Attributes["data-label"]);
        Assert.Null(TryFindByRole<Div>(initialPage, "optional-ffmpeg-remove"));
        Assert.Equal("已安装（2.4 MB）", FindByRole<Span>(initialPage, "optional-onnx-status").Attributes["data-text"]);
        Assert.Equal("重新下载", FindByRole<Div>(initialPage, "optional-onnx-download").Attributes["data-label"]);
        Assert.NotNull(TryFindByRole<Div>(initialPage, "optional-onnx-remove"));

        // Start FFmpeg download -> FFmpeg busy, ONNX stays independently usable
        var ffmpegTask = view.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        Assert.Equal(1, ffmpegInstalls);

        // Repeat FFmpeg download while busy is ignored
        await view.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        Assert.Equal(1, ffmpegInstalls);

        var busyPage = view.BuildGeneralPageForTest();
        Assert.Null(FindByRole<Div>(busyPage, "optional-ffmpeg-download").OnClick);
        Assert.Null(TryFindByRole<Div>(busyPage, "optional-ffmpeg-remove"));
        Assert.Equal("正在连接下载...", FindByRole<Span>(busyPage, "optional-ffmpeg-status").Attributes["data-text"]);
        Assert.Equal("true", FindByRole<Div>(busyPage, "optional-ffmpeg-progress").Attributes["data-indeterminate"]);

        // ONNX row is NOT blocked by FFmpeg busy state
        Assert.NotNull(FindByRole<Div>(busyPage, "optional-onnx-download").OnClick);
        var onnxRemoveBtn = FindByRole<Div>(busyPage, "optional-onnx-remove");
        Assert.NotNull(onnxRemoveBtn.OnClick);
        onnxRemoveBtn.OnClick!(null!);
        Assert.Equal(1, onnxRemoves);

        // Report FFmpeg progress from off-UI thread
        await Task.Run(() => ffmpegProgress!.Report(45.4));
        var progPage = view.BuildGeneralPageForTest();
        Assert.Equal("正在下载... 45%", FindByRole<Span>(progPage, "optional-ffmpeg-status").Attributes["data-text"]);
        var bar = FindByRole<Div>(progPage, "optional-ffmpeg-progress");
        Assert.Equal("false", bar.Attributes["data-indeterminate"]);
        Assert.Equal("45.4", bar.Attributes["data-value"]);

        ffmpegGate.SetResult();
        await ffmpegTask;

        var installedPage = view.BuildGeneralPageForTest();
        Assert.Equal("已安装（10 MB）", FindByRole<Span>(installedPage, "optional-ffmpeg-status").Attributes["data-text"]);
        Assert.Equal("重新下载", FindByRole<Div>(installedPage, "optional-ffmpeg-download").Attributes["data-label"]);
        Assert.NotNull(FindByRole<Div>(installedPage, "optional-ffmpeg-download").OnClick);
        Assert.NotNull(TryFindByRole<Div>(installedPage, "optional-ffmpeg-remove"));
        Assert.Null(TryFindByRole<Div>(installedPage, "optional-ffmpeg-progress"));

        // Reinstall FFmpeg works
        await view.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        Assert.Equal(2, ffmpegInstalls);

        // Remove FFmpeg resets row to not-installed
        FindByRole<Div>(view.BuildGeneralPageForTest(), "optional-ffmpeg-remove").OnClick!(null!);
        Assert.Equal(1, ffmpegRemoves);
        var removedPage = view.BuildGeneralPageForTest();
        Assert.Equal("下载", FindByRole<Div>(removedPage, "optional-ffmpeg-download").Attributes["data-label"]);
        Assert.Null(TryFindByRole<Div>(removedPage, "optional-ffmpeg-remove"));
    }

    [Fact]
    public void OptionalComponents_SystemProvided_NeverRemoves()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var removeCalls = 0;

        var view = CreateView(settings, loc);
        view.IsWindowsPlatformOverride = () => true;
        view.IsAiSupportedOverride = () => false;
        view.OptionalComponentGetStatusOverride = id => new OptionalComponentStatus(
            id,
            IsInstalled: true,
            IsSystemProvided: true,
            InstallDirectory: @"C:\Users\demo\AppData\Local\MExplorer\Components\ffmpeg",
            ResolvedPrimaryPath: @"C:\Windows\System32\ffmpeg.exe",
            InstalledBytes: 0);
        view.OptionalComponentRemoveOverride = _ => removeCalls++;

        var page = view.BuildGeneralPageForTest();
        Assert.Equal("已检测到系统内置版本（ffmpeg.exe）", FindByRole<Span>(page, "optional-ffmpeg-status").Attributes["data-text"]);
        Assert.Equal("重新下载", FindByRole<Div>(page, "optional-ffmpeg-download").Attributes["data-label"]);
        Assert.Null(TryFindByRole<Div>(page, "optional-ffmpeg-remove"));

        // Direct programmatic call must also refuse to remove system-provided component
        view.RemoveOptionalComponent(OptionalComponentId.Ffmpeg);
        Assert.Equal(0, removeCalls);
    }

    [Fact]
    public async Task OptionalComponents_ErrorFeedback_LateProgressIgnored_AndUnmountCancels()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        IProgress<double>? failedProgress = null;
        var view = CreateView(settings, loc);
        view.IsWindowsPlatformOverride = () => true;
        view.IsAiSupportedOverride = () => false;
        view.OptionalComponentGetStatusOverride = id => new OptionalComponentStatus(id, true, false, "/virtual/ffmpeg", "/virtual/ffmpeg/ffmpeg.exe", 512_000);
        view.OptionalComponentInstallOverride = (_, progress, _) =>
        {
            failedProgress = progress;
            return Task.FromException(new IOException("校验失败"));
        };
        view.OptionalComponentRemoveOverride = _ => throw new IOException("文件正在使用");

        // Download failure shows error feedback and ignores late progress
        await view.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        await Task.Run(() => failedProgress?.Report(99));

        var errPage = view.BuildGeneralPageForTest();
        var status = FindByRole<Span>(errPage, "optional-ffmpeg-status");
        Assert.Equal("下载失败：校验失败", status.Attributes["data-text"]);
        Assert.Equal("true", status.Attributes["data-error"]);
        Assert.NotNull(FindByRole<Div>(errPage, "optional-ffmpeg-download").OnClick);

        // Remove failure surfaces error feedback cleanly
        view.RemoveOptionalComponent(OptionalComponentId.Ffmpeg);
        var rmErrPage = view.BuildGeneralPageForTest();
        var rmStatus = FindByRole<Span>(rmErrPage, "optional-ffmpeg-status");
        Assert.Equal("移除失败：文件正在使用", rmStatus.Attributes["data-text"]);
        Assert.Equal("true", rmStatus.Attributes["data-error"]);

        // Unmount cancels active download and ignores off-UI late progress
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken capturedCt = default;
        IProgress<double>? cancelProgress = null;
        view.OptionalComponentInstallOverride = async (_, progress, ct) =>
        {
            capturedCt = ct;
            cancelProgress = progress;
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };

        var inFlight = view.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        await started.Task;
        Assert.False(capturedCt.IsCancellationRequested);

        view.UnmountForTest();
        Assert.True(capturedCt.IsCancellationRequested);
        await inFlight;

        await Task.Run(() => cancelProgress?.Report(77));
        var postUnmountPage = view.BuildGeneralPageForTest();
        Assert.DoesNotContain("77%", FindByRole<Span>(postUnmountPage, "optional-ffmpeg-status").Attributes["data-text"]);
    }

    [Fact]
    public async Task OptionalComponents_SharedService_TempFixtureInstallAndRemove_NoRealNetwork()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "awaui-optional-parity-" + Guid.NewGuid().ToString("N"));
        try
        {
            var zipBytes = CreateInMemoryZip("models/face.onnx", new byte[2048]);
            Uri? requestedUri = null;
            using var http = new HttpClient(new FakeBinaryHttpHandler(req =>
            {
                requestedUri = req.RequestUri;
                var content = new ByteArrayContent(zipBytes);
                content.Headers.ContentLength = zipBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));
            var optionalSvc = new OptionalComponentsService(tempRoot, http);

            var settings = new FakeSettingsService();
            using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
            var view = CreateView(settings, loc, optionalComponents: optionalSvc);
            view.IsWindowsPlatformOverride = () => true;
            view.IsAiSupportedOverride = () => true;

            Assert.False(optionalSvc.GetStatus(OptionalComponentId.OnnxAiModels).IsInstalled);

            await view.DownloadOptionalComponentAsync(OptionalComponentId.OnnxAiModels);

            Assert.Equal(optionalSvc.GetDefaultDownloadUrl(OptionalComponentId.OnnxAiModels), requestedUri?.AbsoluteUri);
            Assert.True(optionalSvc.GetStatus(OptionalComponentId.OnnxAiModels).IsInstalled);
            var installedPage = view.BuildGeneralPageForTest();
            Assert.Equal("重新下载", FindByRole<Div>(installedPage, "optional-onnx-download").Attributes["data-label"]);
            Assert.NotNull(TryFindByRole<Div>(installedPage, "optional-onnx-remove"));

            view.RemoveOptionalComponent(OptionalComponentId.OnnxAiModels);
            Assert.False(optionalSvc.GetStatus(OptionalComponentId.OnnxAiModels).IsInstalled);
            var removedPage = view.BuildGeneralPageForTest();
            Assert.Equal("下载", FindByRole<Div>(removedPage, "optional-onnx-download").Attributes["data-label"]);
            Assert.Null(TryFindByRole<Div>(removedPage, "optional-onnx-remove"));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task OptionalComponents_CrossWindowPerIdGate_BlocksSameIdUntilReturn_AllowsOtherIdParallel()
    {
        var settings = new FakeSettingsService();
        using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        var statuses = new Dictionary<OptionalComponentId, OptionalComponentStatus>
        {
            [OptionalComponentId.Ffmpeg] = new(OptionalComponentId.Ffmpeg, true, false, "/virtual/ffmpeg", "/virtual/ffmpeg/ffmpeg.exe", 5_000_000),
            [OptionalComponentId.OnnxAiModels] = new(OptionalComponentId.OnnxAiModels, false, false, "/virtual/onnx", null, 0)
        };
        var ffmpegStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFfmpeg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken ffmpegCt = default;
        var ffmpegInstalls = 0;
        var ffmpegRemoves = 0;
        var onnxInstalls = 0;
        var onnxRemoves = 0;

        Func<OptionalComponentId, IProgress<double>?, CancellationToken, Task> sharedInstall = async (id, progress, ct) =>
        {
            if (id == OptionalComponentId.Ffmpeg)
            {
                var call = Interlocked.Increment(ref ffmpegInstalls);
                if (call == 1)
                {
                    ffmpegCt = ct;
                    progress?.Report(55);
                    ffmpegStarted.TrySetResult();
                    // Wait until explicit release even after unmount cancels ct
                    await releaseFfmpeg.Task;
                    ct.ThrowIfCancellationRequested();
                }
                statuses[id] = new(id, true, false, "/virtual/ffmpeg", "/virtual/ffmpeg/ffmpeg.exe", 8_000_000);
            }
            else
            {
                Interlocked.Increment(ref onnxInstalls);
                statuses[id] = new(id, true, false, "/virtual/onnx", "/virtual/onnx", 3_000_000);
            }
        };
        Action<OptionalComponentId> sharedRemove = id =>
        {
            if (id == OptionalComponentId.Ffmpeg) Interlocked.Increment(ref ffmpegRemoves);
            else Interlocked.Increment(ref onnxRemoves);
            statuses[id] = new(id, false, false, "/virtual/" + id, null, 0);
        };

        var view1 = CreateView(settings, loc);
        var view2 = CreateView(settings, loc);
        foreach (var v in new[] { view1, view2 })
        {
            v.IsWindowsPlatformOverride = () => true;
            v.IsAiSupportedOverride = () => true;
            v.OptionalComponentGetStatusOverride = id => statuses[id];
            v.OptionalComponentInstallOverride = sharedInstall;
            v.OptionalComponentRemoveOverride = sharedRemove;
        }

        var ffmpegTask1 = view1.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        try
        {
            await ffmpegStarted.Task;
            Assert.Equal(1, ffmpegInstalls);

            // Second view sees FFmpeg busy and cannot install or remove FFmpeg
            var v2BusyPage = view2.BuildGeneralPageForTest();
            Assert.Equal("true", FindByRole<Div>(v2BusyPage, "optional-ffmpeg-download").Attributes["data-busy"]);
            Assert.Null(FindByRole<Div>(v2BusyPage, "optional-ffmpeg-download").OnClick);
            Assert.Null(TryFindByRole<Div>(v2BusyPage, "optional-ffmpeg-remove"));
            await view2.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
            view2.RemoveOptionalComponent(OptionalComponentId.Ffmpeg);
            Assert.Equal(1, ffmpegInstalls);
            Assert.Equal(0, ffmpegRemoves);

            // Different component (ONNX) runs in parallel without blocking on FFmpeg
            await view2.DownloadOptionalComponentAsync(OptionalComponentId.OnnxAiModels);
            Assert.Equal(1, onnxInstalls);
            view2.RemoveOptionalComponent(OptionalComponentId.OnnxAiModels);
            Assert.Equal(1, onnxRemoves);

            // Owner view closes mid-operation -> token cancelled and status override cleared (no stuck "正在下载... 55%")
            view1.UnmountForTest();
            Assert.True(ffmpegCt.IsCancellationRequested);

            // Second view STILL cannot install or remove FFmpeg until old service call actually returns
            await view2.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
            view2.RemoveOptionalComponent(OptionalComponentId.Ffmpeg);
            Assert.Equal(1, ffmpegInstalls);
            Assert.Equal(0, ffmpegRemoves);
        }
        finally
        {
            releaseFfmpeg.TrySetResult();
            await ffmpegTask1;
        }

        // After old service returns: remounted view1 shows clean status (not stuck override) and view2 can operate
        view1.RemountForTest();
        var v1RemountPage = view1.BuildGeneralPageForTest();
        var v1Status = FindByRole<Span>(v1RemountPage, "optional-ffmpeg-status").Attributes["data-text"];
        Assert.DoesNotContain("正在下载", v1Status);
        Assert.DoesNotContain("正在连接", v1Status);
        Assert.Contains("已安装", v1Status);

        await view2.DownloadOptionalComponentAsync(OptionalComponentId.Ffmpeg);
        Assert.Equal(2, ffmpegInstalls);
        view2.RemoveOptionalComponent(OptionalComponentId.Ffmpeg);
        Assert.Equal(1, ffmpegRemoves);
    }

    [Fact]
    public async Task OptionalComponents_SharedService_CancelBeforeCommitPreservesExistingInstall_AndValidatesSha256()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "awaui-optional-cancel-" + Guid.NewGuid().ToString("N"));
        try
        {
            var onnxDir = Path.Combine(tempRoot, "onnx-ai");
            Directory.CreateDirectory(onnxDir);
            var existingFile = Path.Combine(onnxDir, "existing.onnx");
            await File.WriteAllTextAsync(existingFile, "existing-v1", Encoding.UTF8);

            var zipBytes = CreateInMemoryZip("models/new-v2.onnx", Encoding.UTF8.GetBytes("new-v2-model"));
            var validSha256 = Convert.ToHexString(SHA256.HashData(zipBytes));

            using var http = new HttpClient(new FakeBinaryHttpHandler(_ =>
            {
                var content = new ByteArrayContent(zipBytes);
                content.Headers.ContentLength = zipBytes.Length;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }));
            var optionalSvc = new OptionalComponentsService(tempRoot, http);

            // Cancel right as download stream finishes (before staged replacement commit)
            using (var cts = new CancellationTokenSource())
            {
                var cancelOnDownloadEnd = new SynchronousProgress<double>(pct =>
                {
                    if (pct >= 100)
                        cts.Cancel();
                });

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    optionalSvc.InstallFromUrlAsync(
                        OptionalComponentId.OnnxAiModels,
                        expectedSha256: validSha256,
                        progress: cancelOnDownloadEnd,
                        ct: cts.Token));
            }

            // Existing installed component was NOT deleted or replaced, and no temp/staging leftovers remain
            Assert.True(File.Exists(existingFile));
            Assert.Equal("existing-v1", await File.ReadAllTextAsync(existingFile, Encoding.UTF8));
            Assert.False(File.Exists(Path.Combine(onnxDir, "models", "new-v2.onnx")));
            Assert.Empty(Directory.GetFiles(tempRoot, ".download-*.zip"));
            Assert.Empty(Directory.GetDirectories(tempRoot, "*.staging-*"));

            // Pre-cancelled token on InstallFromZipArchive also aborts before staged replacement / deletion
            var localZip = Path.Combine(tempRoot, "synthetic-valid.zip");
            await File.WriteAllBytesAsync(localZip, zipBytes);
            using (var preCancelled = new CancellationTokenSource())
            {
                preCancelled.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() =>
                    optionalSvc.InstallFromZipArchive(OptionalComponentId.OnnxAiModels, localZip, preCancelled.Token));
            }
            Assert.True(File.Exists(existingFile));
            Assert.Equal("existing-v1", await File.ReadAllTextAsync(existingFile, Encoding.UTF8));
            Assert.Empty(Directory.GetDirectories(tempRoot, "*.staging-*"));

            // Existing SHA-256 digest validation remains intact and preserves existing directory on mismatch
            await Assert.ThrowsAsync<IOException>(() =>
                optionalSvc.InstallFromUrlAsync(
                    OptionalComponentId.OnnxAiModels,
                    expectedSha256: new string('0', 64)));
            Assert.True(File.Exists(existingFile));
            Assert.Equal("existing-v1", await File.ReadAllTextAsync(existingFile, Encoding.UTF8));

            // Valid SHA-256 without cancellation commits cleanly
            await optionalSvc.InstallFromUrlAsync(
                OptionalComponentId.OnnxAiModels,
                expectedSha256: validSha256);
            Assert.False(File.Exists(existingFile));
            Assert.True(File.Exists(Path.Combine(onnxDir, "models", "new-v2.onnx")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    // ==================== HELPERS & FAKES ====================

    private static AwSettingsView CreateView(
        FakeSettingsService settings,
        ILocalizationService loc,
        IAppUpdateService? updater = null,
        AppUpdateMonitor? monitor = null,
        OptionalComponentsService? optionalComponents = null)
    {
        var services = new FakeServiceProvider();
        services.Add<ISettingsService>(settings);
        services.Add<ILocalizationService>(loc);
        if (updater != null) services.Add<IAppUpdateService>(updater);
        if (monitor != null) services.Add(monitor);
        if (optionalComponents != null) services.Add(optionalComponents);
        return new AwSettingsView(null!, services, () => { }, initialSection: "general");
    }

    private static byte[] CreateInMemoryZip(string entryPath, byte[] payload)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryPath);
            using var stream = entry.Open();
            stream.Write(payload, 0, payload.Length);
        }
        return ms.ToArray();
    }

    private static T FindByRole<T>(Node root, string role) where T : ElementNode
    {
        var found = TryFindByRole<T>(root, role);
        Assert.NotNull(found);
        return found!;
    }

    private static T? TryFindByRole<T>(Node root, string role) where T : ElementNode
    {
        if (root is T typed && string.Equals(typed.Attributes["data-role"], role, StringComparison.Ordinal))
            return typed;
        if (root is ElementNode element)
        {
            foreach (var child in element.Children)
            {
                var hit = TryFindByRole<T>(child, role);
                if (hit != null) return hit;
            }
        }
        return null;
    }

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];
        public void Add<T>(T instance) where T : class => _map[typeof(T)] = instance;
        public object? GetService(Type serviceType) => _map.TryGetValue(serviceType, out var svc) ? svc : null;
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _store = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _store.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_store.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i)) return (T)(object)i;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _store[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _store[key] = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_store, StringComparer.Ordinal);
    }

    private sealed class FakeAppUpdateService : IAppUpdateService
    {
        public string CurrentVersion { get; set; } = "2.0.54";
        public Uri? UpdatePageUri { get; set; }
        public VersionInfo? Details { get; set; }
        public int GetDetailsCalls { get; private set; }
        public int InstallCalls { get; private set; }
        public VersionInfo? LastInstalledVersion { get; private set; }
        public Func<VersionInfo, IProgress<(double Progress, string Status)>?, CancellationToken, Task>? DownloadAndInstallHandler { get; set; }

        public Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default) => GetVersionDetailsAsync(ct);

        public Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default)
        {
            GetDetailsCalls++;
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Details);
        }

        public Task DownloadAndInstallAsync(
            VersionInfo versionInfo,
            IProgress<(double Progress, string Status)>? progress = null,
            CancellationToken ct = default)
        {
            InstallCalls++;
            LastInstalledVersion = versionInfo;
            if (DownloadAndInstallHandler != null)
                return DownloadAndInstallHandler(versionInfo, progress, ct);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeBinaryHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(responder(request));
        }
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }
}
