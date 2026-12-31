using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    private IssueReportDocument? BuildFreshFeedbackReport()
    {
        // Do not fall back to a stale report after a failed rebuild or privacy change.
        _currentIssueReport = null;
        RefreshIssueReport();
        InvalidateIfMounted();
        return _currentIssueReport;
    }

    private FeedbackActions CreateFeedbackActions() => new(
        BuildFreshFeedbackReport,
        async text =>
        {
            // CopyTextAsync in the general clipboard service does not signal all backend failures.
            var clipboard = AwHostBridge.MainWindow?.Platform?.Clipboard;
            if (clipboard == null) return false;
            await clipboard.SetTextAsync(text);
            var copied = await clipboard.GetTextAsync();
            return string.Equals(copied, text, StringComparison.Ordinal);
        },
        async text =>
        {
            var storage = ResolveStorageProvider();
            if (storage is not { CanSave: true })
                throw new NotSupportedException(Loc("settings.feedback.save_title"));
            using var file = await storage.SaveAuthorizedFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Loc("settings.feedback.save_title"),
                SuggestedFileName = $"macexplorer-feedback-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                DefaultExtension = "txt",
                FileTypeChoices = [new FilePickerFileType("Text") { Patterns = ["*.txt", "*.md"] }],
                ShowOverwritePrompt = true
            });
            if (file == null) return false;
            if (_isUnmounted) return false;
            if (file.Path is not { IsFile: true } || file.TryGetLocalPath() is not { Length: > 0 } localPath)
                throw new IOException("No local save path");
            await using var stream = new FileStream(localPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, useAsync: true);
            await using var writer = new StreamWriter(stream, Encoding.UTF8);
            await writer.WriteAsync(text);
            await writer.FlushAsync();
            return true;
        },
        LaunchCheckedUriAsync,
        async (path, isFile) =>
        {
            var launcher = _services.GetService<IApplicationLauncherService>()
                ?? throw new InvalidOperationException(Loc("settings.feedback.reveal_logs"));
            if (isFile)
                await launcher.RevealInFinderAsync(path);
            else
                await launcher.OpenFileAsync(path);
        },
        (key, success) => ToastManager.Show(Loc(key), success ? "success" : "warning"));

    internal Task CopyFreshIssueReportAsync() => CreateFeedbackActions().CopyAsync();
    internal Task SaveFreshIssueReportAsync() => CreateFeedbackActions().SaveAsync();
    internal Task SubmitFreshIssueReportAsync() => CreateFeedbackActions().SubmitAsync();

    internal async Task RevealIssueLogAsync()
    {
        try
        {
            var directory = RuntimePaths.LogDirectory;
            Directory.CreateDirectory(directory);
            await CreateFeedbackActions().RevealAsync(directory, AppFileLoggerProvider.FindPrimaryLogFile(directory));
        }
        catch
        {
            ToastManager.Show(Loc("settings.feedback.open_failed"), "warning");
        }
    }
}

// Tests can supply isolated reports, chooser, clipboard, launcher and writer without touching
// production logs, the system clipboard, the real filesystem or a browser.
internal sealed class FeedbackActions(
    Func<IssueReportDocument?> freshReport,
    Func<string, Task<bool>> copyText,
    Func<string, Task<bool>> saveAuthorizedText,
    Func<Uri, Task<bool>> openUri,
    Func<string, bool, Task> reveal,
    Action<string, bool> notify)
{
    internal async Task CopyAsync()
    {
        try
        {
            var report = freshReport();
            if (report != null && await copyText(report.Markdown))
            {
                notify("settings.feedback.copied", true);
                return;
            }
        }
        catch { }
        notify("settings.feedback.copy_failed", false);
    }

    internal async Task SaveAsync()
    {
        try
        {
            var report = freshReport();
            if (report == null) throw new InvalidOperationException();
            if (!await saveAuthorizedText(report.Markdown)) return;
            notify("settings.feedback.saved", true);
        }
        catch (OperationCanceledException) { }
        catch
        {
            notify("toast.error", false);
        }
    }

    internal async Task SubmitAsync()
    {
        try
        {
            var report = freshReport();
            if (report == null)
            {
                notify("settings.feedback.open_failed", false);
                return;
            }
            if (report.WasUrlTruncated && !await copyText(report.Markdown))
            {
                // The short URL is incomplete. Never claim the full text was copied.
                notify("settings.feedback.copy_failed", false);
                return;
            }
            if (!await openUri(new Uri(report.GitHubIssueUrl)))
            {
                notify("settings.feedback.open_failed", false);
                return;
            }
            if (report.WasUrlTruncated)
                notify("settings.feedback.truncated_copied", true);
        }
        catch
        {
            notify("settings.feedback.open_failed", false);
        }
    }

    internal async Task RevealAsync(string logDirectory, string? primaryLogFile)
    {
        try
        {
            await reveal(primaryLogFile ?? logDirectory, primaryLogFile != null);
        }
        catch
        {
            notify("settings.feedback.open_failed", false);
        }
    }
}
