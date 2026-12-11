using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Tests;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MacExplorer.UnitTests;

public sealed class IssueReportServiceTests
{
    [Fact]
    public void FileLoggerWritesAndReadsRecentLogLines()
    {
        var dir = Directory.CreateTempSubdirectory("fk-file-logger-");
        try
        {
            using (var provider = new AppFileLoggerProvider(dir.FullName, LogLevel.Information))
            {
                var logger = provider.CreateLogger("MacExplorer.Services.SampleService");
                logger.LogDebug("debug-ignored");
                logger.LogInformation("startup-ok");
                logger.LogWarning("sample-warning");
            }

            var lines = AppFileLoggerProvider.ReadRecentLogLines(dir.FullName, maxLines: 20);
            Assert.Equal(2, lines.Count);
            Assert.DoesNotContain(lines, l => l.Contains("debug-ignored"));
            Assert.Contains(lines, l => l.Contains("[INF] [SampleService] startup-ok"));
            Assert.Contains(lines, l => l.Contains("[WRN] [SampleService] sample-warning"));
            Assert.Equal(Path.Combine(dir.FullName, AppFileLoggerProvider.MainLogFileName),
                AppFileLoggerProvider.FindPrimaryLogFile(dir.FullName));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void IssueReportRedactsPersonalPathsServersAndSecrets()
    {
        var dir = Directory.CreateTempSubdirectory("fk-issue-report-");
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, AppFileLoggerProvider.MainLogFileName),
                "[2026-12-11 10:00:00.000] [WRN] [Sync] Failed opening /Users/alice/SecretProject/payroll.xlsx on sftp://nas.internal:22/share 192.168.1.42 Bearer tok_abc123 sk-1234567890abcdef\n");

            var settings = new InMemorySettingsService();
            using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
            var doc = IssueReportService.Build(
                settings,
                new StubUpdateService("2.0.23"),
                loc,
                fileList: null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: true),
                logDirectory: dir.FullName,
                userName: "alice",
                homeDirectory: "/Users/alice");

            Assert.Contains("## 环境", doc.Markdown);
            Assert.Contains("2.0.23", doc.Markdown);
            Assert.Contains("## 设置", doc.Markdown);
            Assert.Contains("## 最近日志", doc.Markdown);
            Assert.DoesNotContain("alice", doc.Markdown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SecretProject", doc.Markdown);
            Assert.DoesNotContain("payroll.xlsx", doc.Markdown);
            Assert.DoesNotContain("nas.internal", doc.Markdown);
            Assert.DoesNotContain("192.168.1.42", doc.Markdown);
            Assert.DoesNotContain("tok_abc123", doc.Markdown);
            Assert.DoesNotContain("sk-1234567890abcdef", doc.Markdown);
            Assert.StartsWith(IssueReportService.GitHubNewIssueBaseUrl + "?body=", doc.GitHubIssueUrl);
            Assert.False(doc.WasUrlTruncated);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void IssueReportRespectsIncludeLogsFalseAndTruncatesLongLogsForUrl()
    {
        var dir = Directory.CreateTempSubdirectory("fk-issue-truncate-");
        try
        {
            var longLines = new string[80];
            for (var i = 0; i < longLines.Length; i++)
                longLines[i] = $"[2026-12-11 10:00:{i % 60:D2}.000] [WRN] [Test] " + new string('x', 180) + $" #{i}";
            File.WriteAllLines(Path.Combine(dir.FullName, AppFileLoggerProvider.MainLogFileName), longLines);

            var settings = new InMemorySettingsService();
            using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);

            var noLogs = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: false),
                logDirectory: dir.FullName);
            Assert.DoesNotContain("## 最近日志", noLogs.Markdown);

            var withLogs = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: true),
                logDirectory: dir.FullName);
            Assert.True(withLogs.WasUrlTruncated);
            Assert.True(withLogs.GitHubIssueUrl.Length <= 6500);
            Assert.Contains("#79", withLogs.Markdown);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void CrashLogPreservesExceptionHeaderAppFramesAndLineNumbersWhileCompactingFrameworkFrames()
    {
        var dir = Directory.CreateTempSubdirectory("fk-issue-crash-");
        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[14:20:17.924] UI Thread Exception: System.NullReferenceException: Object reference not set to an instance of an object.");
            sb.AppendLine("   at MacExplorer.Views.FinderToolbar.UpdateToolsGridLayout(Boolean showTagsInMore) in /Users/alice/Projects/FKFinder/Views/FinderToolbar.axaml.cs:line 286");
            sb.AppendLine("   at MacExplorer.Views.FinderToolbar.MeasureOverride(Size availableSize) in /Users/alice/Projects/FKFinder/Views/FinderToolbar.axaml.cs:line 255");
            for (var i = 0; i < 32; i++)
                sb.AppendLine($"   at Avalonia.Layout.Layoutable.MeasureCore{i}(Size availableSize)");
            sb.AppendLine();
            File.WriteAllText(Path.Combine(dir.FullName, AppFileLoggerProvider.CrashLogFileName), sb.ToString());

            var settings = new InMemorySettingsService();
            using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);

            var doc = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: true),
                logDirectory: dir.FullName,
                userName: "alice",
                homeDirectory: "/Users/alice");

            // Exception header, message, MacExplorer frames, and :line numbers must survive compaction and redaction.
            Assert.Contains("UI Thread Exception: System.NullReferenceException: Object reference not set", doc.Markdown);
            Assert.Contains("MacExplorer.Views.FinderToolbar.UpdateToolsGridLayout", doc.Markdown);
            Assert.Contains("in ~/<redacted>:line 286", doc.Markdown);
            Assert.Contains("in ~/<redacted>:line 255", doc.Markdown);
            Assert.Contains("framework frames omitted", doc.Markdown);
            Assert.DoesNotContain("alice", doc.Markdown, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("MeasureCore31", doc.Markdown);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void ReportReadsActualSettingsKeysDefaultsAndBackgroundEnabledState()
    {
        var dir = Directory.CreateTempSubdirectory("fk-issue-settings-");
        try
        {
            var settings = new InMemorySettingsService();
            // Defaults: localSend=true, background=default, hidden=true/true/true.
            using var loc = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
            var defaultDoc = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: false),
                logDirectory: dir.FullName);

            Assert.Contains("background=default", defaultDoc.Markdown);
            Assert.Contains("localSend=true", defaultDoc.Markdown);
            Assert.Contains("hidden(system=true, dotFiles=true, dotFolders=true)", defaultDoc.Markdown);

            // Real Hide* keys and disabled background theme JSON must be reported accurately.
            settings.Set("HideSystemFiles", false);
            settings.Set("HideDotFiles", false);
            settings.Set("HideDotFolders", true);
            settings.Set(ILocalSendService.EnabledKey, false);
            settings.Set(BackgroundThemeService.SettingKey, "{\"Enabled\":false,\"PresetId\":\"cyber-hud\",\"ImageFile\":\"secret.png\"}");

            var updatedDoc = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: false),
                logDirectory: dir.FullName);

            Assert.Contains("background=default", updatedDoc.Markdown);
            Assert.Contains("localSend=false", updatedDoc.Markdown);
            Assert.Contains("hidden(system=false, dotFiles=false, dotFolders=true)", updatedDoc.Markdown);
            Assert.DoesNotContain("secret.png", updatedDoc.Markdown);

            // Enabled preset reports preset id; enabled custom image reports "custom" without leaking filename.
            settings.Set(BackgroundThemeService.SettingKey, "{\"Enabled\":true,\"PresetId\":\"cyber-hud\"}");
            var presetDoc = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: false),
                logDirectory: dir.FullName);
            Assert.Contains("background=preset:cyber-hud", presetDoc.Markdown);

            settings.Set(BackgroundThemeService.SettingKey, "{\"Enabled\":true,\"ImageFile\":\"private-family-photo.jpg\"}");
            var customDoc = IssueReportService.Build(
                settings, new StubUpdateService("2.0.23"), loc, null,
                new IssueReportOptions(RedactNames: true, IncludeLogs: false),
                logDirectory: dir.FullName);
            Assert.Contains("background=custom", customDoc.Markdown);
            Assert.DoesNotContain("private-family-photo.jpg", customDoc.Markdown);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void TraceErrorListenerCapturesWarningsAndErrorsWithoutWriteLineNoise()
    {
        var dir = Directory.CreateTempSubdirectory("fk-trace-logger-");
        try
        {
            using (var provider = new AppFileLoggerProvider(dir.FullName, LogLevel.Information))
            {
                provider.AttachTraceErrorListener();
                System.Diagnostics.Trace.WriteLine("avalonia-noisy-trace-line");
                System.Diagnostics.Trace.TraceWarning("native-preview-warning");
                System.Diagnostics.Trace.TraceError("file-drag-error");
            }

            var lines = AppFileLoggerProvider.ReadRecentLogLines(dir.FullName, maxLines: 20);
            Assert.DoesNotContain(lines, l => l.Contains("avalonia-noisy-trace-line"));
            Assert.Contains(lines, l => l.Contains("[WRN] [Trace] native-preview-warning"));
            Assert.Contains(lines, l => l.Contains("[ERR] [Trace] file-drag-error"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private sealed class StubUpdateService(string version) : IAppUpdateService
    {
        public string CurrentVersion => version;
        public Uri? UpdatePageUri => null;
        public Task<VersionInfo?> CheckVersionAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task<VersionInfo?> GetVersionDetailsAsync(CancellationToken ct = default) => Task.FromResult<VersionInfo?>(null);
        public Task DownloadAndInstallAsync(VersionInfo versionInfo, IProgress<(double Progress, string Status)>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }
}
