using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.ViewModels;

namespace MacExplorer.Services.Impl;

internal sealed record IssueReportOptions(bool RedactNames = true, bool IncludeLogs = true);

internal sealed record IssueReportDocument(
    string Markdown,
    string GitHubIssueUrl,
    bool WasUrlTruncated,
    string LogDirectory,
    string? PrimaryLogFile);

internal static partial class IssueReportService
{
    internal const string GitHubRepoUrl = "https://github.com/3egirlsdream/Mac-Explorer";
    internal const string GitHubNewIssueBaseUrl = GitHubRepoUrl + "/issues/new";
    private const int MaxGitHubUrlLength = 6500;

    [GeneratedRegex(@"(?i)(Bearer\s+)[A-Za-z0-9._\-+/=]+")]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(?i)\b(sk-[A-Za-z0-9_\-]{12,}|ghp_[A-Za-z0-9]{16,}|gho_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,})\b")]
    private static partial Regex SecretKeyRegex();

    [GeneratedRegex(@"(?i)((?:api[_-]?key|token|password|passwd|secret)\s*[:=]\s*)([^\s,;""']+)")]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)\b(sftp|smb|ftp|ftps|webdav|webdavs|ssh)://[^\s""'<>]+")]
    private static partial Regex RemoteProtocolUriRegex();

    [GeneratedRegex(@"\b(?:10\.\d{1,3}\.\d{1,3}\.\d{1,3}|192\.168\.\d{1,3}\.\d{1,3}|172\.(?:1[6-9]|2\d|3[01])\.\d{1,3}\.\d{1,3})\b")]
    private static partial Regex PrivateIpRegex();

    [GeneratedRegex(@"/(?:Users|home)/[^/\s""'<>:]+(?:/[^\s""'<>:]*)?")]
    private static partial Regex UserPathRegex();

    [GeneratedRegex(@"/Volumes/[^/\s""'<>:]+(?:/[^\s""'<>:]*)?")]
    private static partial Regex VolumePathRegex();

    [GeneratedRegex(@"(?i)[A-Za-z]:\\Users\\[^\\\s""'<>:]+(?:\\[^\s""'<>:]*)?")]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\s""'<>:]+")]
    private static partial Regex WindowsDrivePathRegex();

    internal static IssueReportDocument Build(
        ISettingsService settings,
        IAppUpdateService appUpdateService,
        ILocalizationService localization,
        FileListViewModel? fileList,
        IssueReportOptions options,
        string? logDirectory = null,
        string? userName = null,
        string? homeDirectory = null)
    {
        var resolvedLogDir = logDirectory ?? ResolveSafeLogDirectory();
        var resolvedHome = homeDirectory ?? ResolveSafeHomeDirectory();
        var resolvedUser = userName ?? Environment.UserName;
        var primaryLog = AppFileLoggerProvider.FindPrimaryLogFile(resolvedLogDir);

        var envAndSettings = BuildEnvironmentAndSettingsSection(settings, appUpdateService, localization, fileList);
        var logEntries = options.IncludeLogs
            ? AppFileLoggerProvider.ReadRecentLogEntries(resolvedLogDir, maxLines: 80)
            : [];

        var sanitizedEntries = logEntries
            .Select(entry => (IReadOnlyList<string>)entry
                .Select(line => Sanitize(line, options.RedactNames, resolvedUser, resolvedHome))
                .ToArray())
            .ToList();

        var sanitizedLines = FlattenEntries(sanitizedEntries);
        var fullMarkdown = ComposeMarkdown(envAndSettings, sanitizedLines, options.IncludeLogs, localization);
        var (issueUrl, wasTruncated) = BuildGitHubIssueUrl(envAndSettings, sanitizedEntries, options.IncludeLogs, localization);

        return new IssueReportDocument(fullMarkdown, issueUrl, wasTruncated, resolvedLogDir, primaryLog);
    }

    private static string ResolveSafeHomeDirectory()
    {
        try { return RuntimePaths.HomeDirectory; }
        catch (DllNotFoundException) { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); }
    }

    private static string ResolveSafeLogDirectory()
    {
        try { return RuntimePaths.LogDirectory; }
        catch (DllNotFoundException)
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                AppBranding.DataDirectoryName,
                "Logs");
        }
    }

    internal static string Sanitize(string input, bool redactNames, string? userName = null, string? homeDirectory = null)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;

        // Always strip secrets regardless of user privacy toggle.
        var result = BearerTokenRegex().Replace(input, "$1<redacted>");
        result = SecretKeyRegex().Replace(result, "<redacted>");
        result = KeyValueSecretRegex().Replace(result, "$1<redacted>");

        if (!redactNames) return result;

        var home = homeDirectory ?? ResolveSafeHomeDirectory();
        if (!string.IsNullOrWhiteSpace(home) && home.Length > 1)
        {
            var trimmedHome = home.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            result = RedactPrefixedPath(result, trimmedHome, "~");
        }

        result = UserPathRegex().Replace(result, match => RedactSegments(match.Value, isVolume: false));
        result = VolumePathRegex().Replace(result, match => RedactSegments(match.Value, isVolume: true));
        result = WindowsUserPathRegex().Replace(result, match => RedactWindowsUserPath(match.Value));
        result = WindowsDrivePathRegex().Replace(result, "<drive>\\<redacted>");
        result = RemoteProtocolUriRegex().Replace(result, "$1://<server>");
        result = PrivateIpRegex().Replace(result, "<local-ip>");

        var user = userName ?? Environment.UserName;
        if (!string.IsNullOrWhiteSpace(user) && user.Length >= 3)
        {
            result = Regex.Replace(result, $@"(?<![A-Za-z0-9_]){Regex.Escape(user)}(?![A-Za-z0-9_])",
                "<user>", RegexOptions.IgnoreCase);
        }

        return result;
    }

    private static string RedactPrefixedPath(string text, string prefix, string replacementRoot)
    {
        var index = 0;
        var sb = new StringBuilder(text.Length);
        while (index < text.Length)
        {
            var found = text.IndexOf(prefix, index, StringComparison.OrdinalIgnoreCase);
            if (found < 0)
            {
                sb.Append(text, index, text.Length - index);
                break;
            }
            sb.Append(text, index, found - index);
            var end = found + prefix.Length;
            while (end < text.Length
                   && !char.IsWhiteSpace(text[end])
                   && text[end] is not '"' and not '\'' and not '<' and not '>' and not ')' and not ']' and not ':' and not ',' and not ';')
                end++;

            var tail = text[(found + prefix.Length)..end];
            if (string.IsNullOrEmpty(tail))
                sb.Append(replacementRoot);
            else
                sb.Append(replacementRoot).Append('/').Append("<redacted>");

            index = end;
        }
        return sb.ToString();
    }

    private static string RedactSegments(string path, bool isVolume)
    {
        if (isVolume)
        {
            var rest = path["/Volumes/".Length..];
            var slash = rest.IndexOf('/');
            return slash < 0 ? "/Volumes/<volume>" : "/Volumes/<volume>/<redacted>";
        }

        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return "~";
        return "~/<redacted>";
    }

    private static string RedactWindowsUserPath(string path)
    {
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // parts[0] = "C:", parts[1] = "Users", parts[2] = "<username>"
        if (parts.Length <= 3) return "~";
        return "~\\<redacted>";
    }

    private static string BuildEnvironmentAndSettingsSection(
        ISettingsService settings,
        IAppUpdateService appUpdateService,
        ILocalizationService localization,
        FileListViewModel? fileList)
    {
        var channel = DistributionChannel.IsAppStore
            ? localization["about.channel.store"]
            : localization["about.channel.website"];
        var arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        var os = FormatOperatingSystem();
        var locale = !string.IsNullOrWhiteSpace(localization.Culture?.Name)
            ? localization.Culture.Name
            : CultureInfo.CurrentUICulture.Name;

        var theme = settings.Get("theme_mode", "system");
        if (string.IsNullOrWhiteSpace(theme)) theme = "system";

        var typography = settings.Get(TypographyService.SettingKey, "standard");
        if (string.IsNullOrWhiteSpace(typography)) typography = "standard";

        var bgTheme = FormatBackgroundTheme(settings);
        var restoreTabs = settings.Get(FolderTabSession.EnabledKey, false);
        var concurrency = Math.Clamp(settings.Get("FileTaskConcurrency", 2), 1, 4);
        var selectAfterPaste = settings.Get(FileListViewModel.SelectAfterPasteSettingKey, true);
        var fileDelivery = settings.Get(FileDeliveryService.EnabledKey, true);
        var localSend = settings.Get(ILocalSendService.EnabledKey, true);
        var copilot = settings.Get(Copilot.CopilotSettings.EnabledKey, false);
        var hideSystem = fileList?.HideSystemFiles ?? settings.Get("HideSystemFiles", true);
        var hideDotFiles = fileList?.HideDotFiles ?? settings.Get("HideDotFiles", true);
        var hideDotFolders = fileList?.HideDotFolders ?? settings.Get("HideDotFolders", true);
        var folderCovers = settings.Get(FileListViewModel.FolderPhotoCoverSettingKey, false);

        var sb = new StringBuilder();
        sb.AppendLine($"## {localization["about.report.section.env"]}");
        sb.AppendLine();
        sb.AppendLine($"- {AppBranding.Name}: {appUpdateService.CurrentVersion} · {channel} ({arch})");
        sb.AppendLine($"- OS: {os}");
        sb.AppendLine($"- Locale: {locale}");
        sb.AppendLine();
        sb.AppendLine($"## {localization["about.report.section.settings"]}");
        sb.AppendLine();
        sb.AppendLine($"- theme={theme}, typography={typography}, background={bgTheme}");
        sb.AppendLine($"- hidden(system={Bool(hideSystem)}, dotFiles={Bool(hideDotFiles)}, dotFolders={Bool(hideDotFolders)}), folderCovers={Bool(folderCovers)}");
        sb.AppendLine($"- restoreTabs={Bool(restoreTabs)}, concurrency={concurrency}, selectAfterPaste={Bool(selectAfterPaste)}");
        sb.AppendLine($"- fileDelivery={Bool(fileDelivery)}, localSend={Bool(localSend)}, copilot={Bool(copilot)}");
        return sb.ToString().TrimEnd();
    }

    private static string FormatOperatingSystem()
    {
        if (OperatingSystem.IsMacOS())
        {
            var version = Environment.OSVersion.Version;
            if (version.Major > 0)
            {
                var versionText = version.Build >= 0
                    ? $"{version.Major}.{version.Minor}.{version.Build}"
                    : $"{version.Major}.{version.Minor}";
                return $"macOS {versionText}";
            }
        }
        return RuntimeInformation.OSDescription.Trim();
    }

    private static string FormatBackgroundTheme(ISettingsService settings)
    {
        var raw = settings.Get(BackgroundThemeService.SettingKey);
        if (string.IsNullOrWhiteSpace(raw)) return "default";
        try
        {
            var options = JsonSerializer.Deserialize(raw, AppJsonContext.Default.BackgroundThemeOptions);
            if (options == null || !options.Enabled) return "default";
            var preset = BackgroundThemePresets.MigrateId(options.PresetId ?? "");
            return !string.IsNullOrWhiteSpace(preset) ? $"preset:{preset}" : "custom";
        }
        catch (JsonException)
        {
            return "default";
        }
    }

    private static List<string> FlattenEntries(IReadOnlyList<IReadOnlyList<string>> entries)
    {
        var lines = new List<string>(entries.Sum(e => e.Count));
        foreach (var entry in entries)
            lines.AddRange(entry);
        return lines;
    }

    private static string ComposeMarkdown(
        string envAndSettings,
        IReadOnlyList<string> logLines,
        bool includeLogs,
        ILocalizationService localization,
        string? logNotice = null)
    {
        var sb = new StringBuilder(envAndSettings);
        if (includeLogs)
        {
            sb.AppendLine();
            sb.AppendLine();
            sb.AppendLine($"## {localization["about.report.section.logs"]}");
            sb.AppendLine();
            if (!string.IsNullOrWhiteSpace(logNotice))
            {
                sb.AppendLine(logNotice);
                sb.AppendLine();
            }
            if (logLines.Count == 0)
            {
                sb.AppendLine(localization["about.report.no_logs"]);
            }
            else
            {
                sb.AppendLine("```log");
                foreach (var line in logLines)
                    sb.AppendLine(line);
                sb.Append("```");
            }
        }
        return sb.ToString();
    }

    private static (string Url, bool WasTruncated) BuildGitHubIssueUrl(
        string envAndSettings,
        IReadOnlyList<IReadOnlyList<string>> logEntries,
        bool includeLogs,
        ILocalizationService localization)
    {
        var header = $"## {localization["about.report.section.description"]}\n\n<!-- {localization["about.report.description_placeholder"]} -->\n\n";

        string BuildUrl(string body) => $"{GitHubNewIssueBaseUrl}?body={Uri.EscapeDataString(body)}";

        var fullLines = FlattenEntries(logEntries);
        var fullBody = header + ComposeMarkdown(envAndSettings, fullLines, includeLogs, localization);
        var fullUrl = BuildUrl(fullBody);
        if (fullUrl.Length <= MaxGitHubUrlLength)
            return (fullUrl, false);

        if (includeLogs && logEntries.Count > 0)
        {
            var notice = $"<!-- {localization["about.report.url_truncated_note"]} -->";

            // Drop oldest complete entries first so exception headers and app frames stay intact.
            for (var drop = 1; drop < logEntries.Count; drop++)
            {
                var remaining = logEntries.Skip(drop).ToList();
                while (remaining.Count > 0 && remaining[0].Count == 1 && remaining[0][0] == "--- crash log ---")
                    remaining.RemoveAt(0);
                if (remaining.Count == 0) break;

                var candidateBody = header + ComposeMarkdown(envAndSettings, FlattenEntries(remaining), includeLogs: true, localization, notice);
                var candidateUrl = BuildUrl(candidateBody);
                if (candidateUrl.Length <= MaxGitHubUrlLength)
                    return (candidateUrl, true);
            }

            // If even the single latest entry exceeds the URL budget, keep its top lines (header + app frames).
            var latest = logEntries[^1];
            for (var keep = latest.Count - 1; keep >= 1; keep--)
            {
                var head = new List<string>(keep + 1);
                for (var i = 0; i < keep; i++) head.Add(latest[i]);
                head.Add("   ... (truncated for URL)");

                var candidateBody = header + ComposeMarkdown(envAndSettings, head, includeLogs: true, localization, notice);
                var candidateUrl = BuildUrl(candidateBody);
                if (candidateUrl.Length <= MaxGitHubUrlLength)
                    return (candidateUrl, true);
            }

            var noticeOnlyBody = header + ComposeMarkdown(envAndSettings, Array.Empty<string>(), includeLogs: true, localization, notice);
            var noticeOnlyUrl = BuildUrl(noticeOnlyBody);
            if (noticeOnlyUrl.Length <= MaxGitHubUrlLength)
                return (noticeOnlyUrl, true);
        }

        var minimalBody = header + envAndSettings;
        return (BuildUrl(minimalBody), true);
    }

    private static string Bool(bool value) => value ? "true" : "false";
}
