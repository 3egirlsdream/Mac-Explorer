using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private IssueReportDocument? _currentIssueReport;

    private void RefreshIssueReportPreview()
    {
        if (!IsPageLoaded("about")) return;
        var options = new IssueReportOptions(
            RedactNames: RedactReportCheckBox.IsChecked != false,
            IncludeLogs: IncludeLogsCheckBox.IsChecked != false);
        _currentIssueReport = IssueReportService.Build(
            _settingsService,
            _appUpdateService,
            _localizationService,
            ViewModel,
            options);
        IssueReportPreviewBox.Text = _currentIssueReport.Markdown;
    }

    private void OnToggleIssueReport(object? sender, RoutedEventArgs e)
    {
        var expanded = !IssueReportBody.IsVisible;
        IssueReportBody.IsVisible = expanded;
        IssueReportToggleButton.Classes.Set("expanded", expanded);
        IssueReportChevron.Data = Geometry.Parse(expanded ? Assets.Icons.ChevronUp : Assets.Icons.ChevronDown);
        if (expanded) RefreshIssueReportPreview();
    }

    private void OnIssueReportOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        RefreshIssueReportPreview();
    }

    private void OnRefreshIssueReport(object? sender, RoutedEventArgs e)
    {
        RefreshIssueReportPreview();
    }

    private async void OnFeedback(object? sender, RoutedEventArgs e)
    {
        RefreshIssueReportPreview();
        var report = _currentIssueReport;
        if (report == null) return;

        try
        {
            if (report.WasUrlTruncated && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(report.Markdown);
            }

            if (HostLauncher == null || !await HostLauncher.LaunchUriAsync(new Uri(report.GitHubIssueUrl)))
            {
                ShowErrorToast(_localizationService["settings.feedback.open_failed"]);
                return;
            }

            if (report.WasUrlTruncated)
                ShowSuccessToast(_localizationService["settings.feedback.truncated_copied"]);
        }
        catch (Exception)
        {
            ShowErrorToast(_localizationService["settings.feedback.open_failed"]);
        }
    }

    private async void OnCopyIssueReport(object? sender, RoutedEventArgs e)
    {
        RefreshIssueReportPreview();
        var report = _currentIssueReport;
        if (report == null) return;

        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard)
            {
                ShowErrorToast(_localizationService["settings.feedback.copy_failed"]);
                return;
            }
            await clipboard.SetTextAsync(report.Markdown);
            ShowSuccessToast(_localizationService["settings.feedback.copied"]);
        }
        catch (Exception)
        {
            ShowErrorToast(_localizationService["settings.feedback.copy_failed"]);
        }
    }

    private async void OnSaveIssueReport(object? sender, RoutedEventArgs e)
    {
        RefreshIssueReportPreview();
        var report = _currentIssueReport;
        if (report == null || HostStorageProvider is not { } storage) return;

        try
        {
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = _localizationService["settings.feedback.save_title"],
                SuggestedFileName = $"macexplorer-feedback-{timestamp}.txt",
                DefaultExtension = "txt",
                FileTypeChoices =
                [
                    new FilePickerFileType("Text") { Patterns = ["*.txt", "*.md"] }
                ]
            });
            if (file == null) return;

            await using var stream = await file.OpenWriteAsync();
            await using var writer = new StreamWriter(stream, Encoding.UTF8);
            await writer.WriteAsync(report.Markdown);
            ShowSuccessToast(_localizationService["settings.feedback.saved"]);
        }
        catch (Exception ex)
        {
            ShowErrorToast(ex.Message);
        }
    }

    private async void OnRevealLogFile(object? sender, RoutedEventArgs e)
    {
        var logDir = RuntimePaths.LogDirectory;
        try
        {
            Directory.CreateDirectory(logDir);
            if (OpenDirectory != null)
            {
                await OpenDirectory(logDir);
                return;
            }

            if (OperatingSystem.IsMacOS())
            {
                var primaryLog = AppFileLoggerProvider.FindPrimaryLogFile(logDir);
                var args = primaryLog != null ? $"-R \"{primaryLog}\"" : $"\"{logDir}\"";
                Process.Start(new ProcessStartInfo("open", args) { UseShellExecute = false });
                return;
            }

            if (HostLauncher != null)
                await HostLauncher.LaunchDirectoryInfoAsync(new DirectoryInfo(logDir));
        }
        catch (Exception ex)
        {
            ShowErrorToast(ex.Message);
        }
    }
}
