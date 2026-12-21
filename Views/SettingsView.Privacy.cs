using System;
using Avalonia.Interactivity;
using MacExplorer.Services.Impl;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class SettingsView
{
    private bool _changingPhotoConsent;

    private static PhotoLocationConsent? TryGetPhotoConsent()
    {
        try { return App.Services?.GetService<PhotoLocationConsent>(); }
        catch (ObjectDisposedException) { return null; }
    }

    private void LoadPrivacySettings()
    {
        var consent = TryGetPhotoConsent();
        var photoLocationSupported = !OperatingSystem.IsWindows();
        PrivacySection.IsVisible = photoLocationSupported;
        PhotoLocationToggle.IsChecked = photoLocationSupported && consent?.Enabled == true;
        PhotoLocationToggle.IsEnabled = photoLocationSupported && consent != null;
        if (!photoLocationSupported)
            PhotoLocationStatus.Text = string.Empty;
    }

    private void RefreshCopilotConsent()
    {
        try
        {
            var allowed = CopilotConnection.HasMetadataConsent();
            CopilotConsentStatus.Text = allowed
                ? LocalizationText.Get("已允许向配置的 AI 服务分享文件信息；应用内无需重复授权。")
                : LocalizationText.Get("尚未许可；首次发送需要授权。");
        }
        catch (Exception ex) { CopilotConsentStatus.Text = ex.Message; }
    }

    private async void OnPhotoLocationChanged(object? sender, RoutedEventArgs e)
    {
        if (_initializing || _changingPhotoConsent || TryGetPhotoConsent() is not { } consent) return;
        _changingPhotoConsent = true;
        try
        {
            var allowed = PhotoLocationToggle.IsChecked == true;
            if (allowed == consent.Enabled) return;
            if (allowed)
            {
                if (HostWindow is not { } owner)
                {
                    PhotoLocationToggle.IsChecked = consent.Enabled;
                    return;
                }
                var confirm = new ConfirmDialog(
                    LocalizationText.Get("允许照片地点联网解析"),
                    LocalizationText.Get("照片 GPS 经纬度会发送给 Apple 的地理编码服务，用于转换为地点名称。可随时在设置中关闭。本地坐标、OCR 和其他分析无需此授权；已有记录不会自动重分析。"),
                    LocalizationText.Get("允许"),
                    LocalizationText.Get("取消"));
                allowed = await confirm.ShowDialog<bool>(owner);
            }
            consent.SetAllowed(allowed);
            PhotoLocationToggle.IsChecked = allowed;
            PhotoLocationStatus.Text = allowed
                ? LocalizationText.Get("已允许；仅后续需要分析的照片可联网解析。")
                : LocalizationText.Get("已关闭；后续请求使用本地坐标。已有结果保留。");
        }
        catch (Exception ex) { PhotoLocationToggle.IsChecked = consent.Enabled; PhotoLocationStatus.Text = ex.Message; }
        finally { _changingPhotoConsent = false; }
    }

    private void OnRevokeCopilotConsent(object? sender, RoutedEventArgs e)
    {
        try
        {
            CopilotConnection.RevokeMetadataSharing();
            RefreshCopilotConsent();
        }
        catch (Exception ex)
        {
            CopilotConsentStatus.Text = LocalizationText.Get("撤回未能保存：{0} 当前会话已停止后续分享；请修复存储后重试，避免重启后恢复旧许可。", ex.Message);
        }
    }

    private async void OnPrivacyPolicy(object? sender, RoutedEventArgs e)
    {
        if (HostWindow is not { } owner) return;
        try { await PrivacyPolicy.ShowAsync(owner); }
        catch (Exception ex) { PrivacyPolicyStatus.Text = ex.Message; }
    }
}
