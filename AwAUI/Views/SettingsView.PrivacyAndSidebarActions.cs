using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using AppIcons = MacExplorer.Assets.Icons;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Copilot;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    private bool _photoConsentBusy;
    private bool _sidebarMutationBusy;
    private string? _copilotConsentError;

    // Confirmation is a decision, not a write: cancel/dismiss must never update the lease.
    internal static async Task<bool> ApplyConfirmedSettingsMutationAsync(
        Func<Task<bool>>? confirm, Func<bool> ownerActive, Func<Task> mutate)
    {
        if (!ownerActive()) return false;
        if (confirm != null && !await confirm()) return false;
        if (!ownerActive()) return false;
        await mutate();
        return true;
    }

    private Div BuildPhotoLocationConsentSwitch(PhotoLocationConsent? consent)
        => GlobalControls.CompactToggleSwitch(consent?.Enabled == true,
            on => _ = ChangePhotoLocationConsentAsync(consent, on),
            isEnabled: consent != null && !_photoConsentBusy,
            ariaLabel: Loc("settings.photo_location"),
            tooltip: Loc("settings.photo_location.description"));

    private async Task ChangePhotoLocationConsentAsync(PhotoLocationConsent? consent, bool enabled)
    {
        if (consent == null || _photoConsentBusy || !IsOwnerActive || consent.Enabled == enabled)
            return;
        _photoConsentBusy = true;
        Invalidate();
        try
        {
            var changed = await ApplyConfirmedSettingsMutationAsync(
                enabled ? () => AwCoreDialogs.ConfirmAsync(
                    Loc("允许照片地点联网解析"),
                    Loc("照片 GPS 经纬度会发送给 Apple 的地理编码服务，用于转换为地点名称。可随时在设置中关闭。本地坐标、OCR 和其他分析无需此授权；已有记录不会自动重分析。"),
                    Loc("允许"), Loc("取消")) : null,
                () => IsOwnerActive && _section == "general",
                () => RunOnUiThreadAsync(() =>
                {
                    consent.SetAllowed(enabled);
                    return Task.CompletedTask;
                }));
            if (changed)
                _photoLocationStatus = enabled
                    ? Loc("已允许；仅后续需要分析的照片可联网解析。")
                    : Loc("已关闭；后续请求使用本地坐标。已有结果保留。");
        }
        catch (Exception ex) { _photoLocationStatus = ex.Message; }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                _photoConsentBusy = false;
                if (IsOwnerActive) Invalidate();
                return Task.CompletedTask;
            });
        }
    }

    // The original settings page can revoke only. New grants belong to the informed
    // first-send privacy consent in the actual Copilot workflow.
    private Div BuildCopilotConsentGroup(CopilotSettings copilot)
    {
        var allowed = false;
        string? readError = null;
        try { allowed = copilot.HasMetadataConsent(); }
        catch (Exception ex) { readError = ex.Message; }

        var revoke = GlobalControls.Button(Loc("撤回许可"), () =>
        {
            try
            {
                copilot.RevokeMetadataSharing();
                _copilotConsentError = null;
            }
            catch (Exception ex)
            {
                _copilotConsentError = Loc("撤回未能保存：{0} 当前会话已停止后续分享；请修复存储后重试，避免重启后恢复旧许可。", ex.Message);
            }
            Invalidate();
        }, "secondary", compact: true);
        // Keep revoke available even after a failed persist/read so the user can retry.
        var result = BuildGroup(BuildRow(Loc("文件信息共享许可"), revoke,
            readError ?? (allowed
                ? Loc("已允许向配置的 AI 服务分享文件信息；应用内无需重复授权。")
                : Loc("尚未许可；首次发送需要授权。"))));
        if (!string.IsNullOrEmpty(_copilotConsentError))
            result.Children.Add(BuildInlineStatus(_copilotConsentError, isError: true));
        return result;
    }

    private async Task ConfirmSidebarMutationAsync(
        string title, string description, string label, bool danger, Func<Task> action, Action completed)
    {
        if (_sidebarMutationBusy || !IsOwnerActive) return;
        _sidebarMutationBusy = true;
        try
        {
            var didChange = await ApplyConfirmedSettingsMutationAsync(
                () => AwCoreDialogs.ConfirmAsync(title, description, label, Loc("取消"), danger),
                () => IsOwnerActive && _section == "sidebar",
                () => RunOnUiThreadAsync(action));
            if (didChange)
                await RunOnUiThreadAsync(() =>
                {
                    if (IsOwnerActive)
                    {
                        completed();
                        _sidebarPreviewVersion++;
                        Invalidate();
                    }
                    return Task.CompletedTask;
                });
        }
        catch (Exception ex)
        {
            await RunOnUiThreadAsync(() =>
            {
                if (IsOwnerActive)
                    ToastManager.Show(Loc("sidebar.groups.operation_failed", ex.Message), "error");
                return Task.CompletedTask;
            });
        }
        finally { _sidebarMutationBusy = false; }
    }

    private void RequestSidebarDefaultsRestore()
    {
        _ = ConfirmSidebarMutationAsync(
            Loc("sidebar.settings.reset_defaults"), Loc("sidebar.settings.reset_confirm"),
            Loc("sidebar.settings.reset_defaults"), false,
            () =>
            {
                _fileList.ResetSidebarDefaults();
                return Task.CompletedTask;
            },
            () => RefreshSidebarPresetSettings(_services.GetService<ISettingsService>()));
    }

    private void RequestSidebarGroupDelete(IPinnedFolderService? service, int groupId, string groupName)
    {
        if (service == null) return;
        _ = ConfirmSidebarMutationAsync(
            Loc("sidebar.groups.delete"), Loc("sidebar.groups.delete_message", groupName),
            Loc("sidebar.groups.delete"), true,
            () => service.DeleteGroupAsync(groupId), () => { });
    }

    private void RefreshSidebarPresetSettings(ISettingsService? settings)
    {
        _sidebarShowTreeExpand = settings?.Get("sidebar_show_folder_tree_expand_button", true) ?? true;
        _sidebarLayoutMode = FileListViewModel.NormalizeSidebarLayoutMode(
            settings?.Get(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList)
            ?? FileListViewModel.SidebarLayoutList);
    }

    private void ShowSidebarGuideParityModal()
    {
        var settings = _services.GetService<ISettingsService>();
        if (settings == null || !IsOwnerActive) return;
        AwModalHost.Show(Loc("sidebar.onboarding.title"), close =>
            new SidebarGuideParityContent(_fileList, (preset, _) =>
            {
                if (!IsOwnerActive || _section != "sidebar") { close(); return; }
                try
                {
                    SidebarOnboardingService.ApplyPreset(preset, settings, _fileList);
                    SidebarOnboardingService.MarkCompleted(settings);
                    RefreshSidebarPresetSettings(settings);
                    _sidebarPreviewVersion++;
                    Invalidate();
                    close();
                }
                catch (Exception ex)
                {
                    ToastManager.Show(Loc("sidebar.groups.operation_failed", ex.Message), "error");
                    close();
                }
            }, close),
            width: 680, maxHeight: 640);
    }
}

// Selection only updates the miniature; only one explicit finish action can persist.
internal sealed class SidebarGuideParityContent(
    FileListViewModel? viewModel, Action<SidebarOnboardingPreset, bool> finish, Action cancel) : Component
{
    private SidebarOnboardingPreset _selected = SidebarOnboardingPreset.Recommended;
    private bool _finished;
    private int _previewVersion;

    internal Node BuildForTest() => Build();
    internal SidebarOnboardingPreset SelectedForTest => _selected;

    private void Select(SidebarOnboardingPreset preset)
    {
        if (_finished || _selected == preset) return;
        _selected = preset;
        _previewVersion++;
        if (IsMounted) Invalidate();
    }

    private void Finish(bool configure)
    {
        if (_finished) return;
        _finished = true;
        finish(_selected, configure);
    }

    private void Cancel()
    {
        if (_finished) return;
        _finished = true;
        cancel();
    }

    private static string L(string key) => LocalizationText.Get(key);

    private SidebarPreviewSnapshot CreateSnapshot()
    {
        var preset = _selected;
        var vm = viewModel;
        // Match the reference preset miniature without changing any sidebar setting.
        var isMac = !OperatingSystem.IsWindows();
        var aiSupported = AiViewModel.IsSupportedOnCurrentPlatform;
        var userName = !string.IsNullOrWhiteSpace(vm?.UserName) ? vm.UserName : L("个人");
        var sysDisk = !string.IsNullOrWhiteSpace(vm?.VolumeName)
            ? vm.VolumeName
            : (isMac ? "Macintosh HD" : Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\"));
        var locationsTitle = LocalizationText.Get(isMac ? "sidebar.locations.this_mac" : "sidebar.locations.this_pc");
        var trashLabel = isMac ? LocalizationText.Get("废纸篓") : "回收站";

        var showTree = preset != SidebarOnboardingPreset.Minimal;
        var sections = new List<SidebarPreviewSection>();

        var favItems = new List<SidebarPreviewItem>();
        if (preset != SidebarOnboardingPreset.Minimal)
            favItems.Add(new SidebarPreviewItem(userName, AppIcons.Person, "", "#3B82F6"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("桌面"), AppIcons.Desktop, "", "#0EA5E9"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("文稿"), AppIcons.FileText, "", "#6366F1"));
        favItems.Add(new SidebarPreviewItem(LocalizationText.Get("下载"), AppIcons.Download, "", "#10B981"));
        if (preset != SidebarOnboardingPreset.Minimal)
        {
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("图片"), AppIcons.Image, "", "#F59E0B"));
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("音乐"), AppIcons.Music, "", "#EC4899"));
            favItems.Add(new SidebarPreviewItem(LocalizationText.Get("sidebar.settings.pinned_folders_sub"), AppIcons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true));
        }
        sections.Add(new SidebarPreviewSection("favorites", LocalizationText.Get("ui.318"), favItems));

        var locItems = new List<SidebarPreviewItem>
        {
            new(sysDisk, AppIcons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true)
        };
        if (preset != SidebarOnboardingPreset.Minimal)
        {
            if (!isMac && vm != null)
            {
                foreach (var disk in vm.LocalDiskTreeItems.Where(d => !d.IsSystemDisk).Take(2))
                    locItems.Add(new SidebarPreviewItem(disk.DisplayName, AppIcons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true));
            }
            locItems.Add(new SidebarPreviewItem(LocalizationText.Get("network.title"), AppIcons.Network, "", "#0EA5E9"));
            if (isMac)
                locItems.Add(new SidebarPreviewItem(LocalizationText.Get("应用程序"), AppIcons.Apps, "", "#8B5CF6"));
        }
        locItems.Add(new SidebarPreviewItem(trashLabel, AppIcons.Trash, "", "#94A3B8"));
        sections.Add(new SidebarPreviewSection("locations", locationsTitle, locItems));

        if (preset != SidebarOnboardingPreset.Minimal)
        {
            sections.Add(new SidebarPreviewSection("plugins", LocalizationText.Get("ui.183"),
            [
                new SidebarPreviewItem(LocalizationText.Get("gitw.title"), AppIcons.GitBranch, "SidebarIconGitBrush", BadgeText: "2")
            ]));
        }

        if (preset == SidebarOnboardingPreset.Full && aiSupported)
        {
            sections.Add(new SidebarPreviewSection("ai", LocalizationText.Get("ui.131"),
            [
                new SidebarPreviewItem(LocalizationText.Get("ui.143"), AppIcons.People, "SidebarIconAiBrush"),
                new SidebarPreviewItem(LocalizationText.Get("ui.152"), AppIcons.Grid, "SidebarIconAiBrush"),
                new SidebarPreviewItem(LocalizationText.Get("ui.196"), AppIcons.Search, "SidebarIconAiBrush")
            ]));
        }

        return new SidebarPreviewSnapshot(sections, showTree);
    }

    protected override Node Build()
    {
        var root = new Div { Style = "padding:16px;display:flex;flex-direction:column;gap:14px;" };
        root.Children.Add(new Span(L("sidebar.onboarding.subtitle"))
            { Style = "font-size:13px;color:var(--text-secondary);white-space:pre-wrap;" });
        var columns = new Div { Style = "display:flex;flex-direction:row;align-items:flex-start;gap:14px;" };
        var choices = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:8px;" };
        foreach (var (preset, key) in new[]
        {
            (SidebarOnboardingPreset.Recommended, "recommended"),
            (SidebarOnboardingPreset.Minimal, "minimal"),
            (SidebarOnboardingPreset.Full, "full")
        })
        {
            var selected = _selected == preset;
            var card = new Div
            {
                Style = "display:flex;flex-direction:column;gap:5px;padding:12px;border-radius:10px;cursor:pointer;background:var(--dialog-group-bg);border:1px solid;"
                    + (selected ? "border-color:var(--accent);" : "border-color:transparent;"),
                OnClick = _ => Select(preset),
                TabIndex = 0
            };
            card.Attributes["data-role"] = $"sidebar-guide-{key}";
            card.Attributes["role"] = "radio";
            card.Attributes["aria-checked"] = selected ? "true" : "false";
            card.OnKeyDown = ev =>
            {
                if (ev.Key is " " or "Space" or "Enter") { Select(preset); ev.PreventDefault(); }
            };
            card.Children.Add(new Span(L($"sidebar.onboarding.preset_{key}"))
                { Style = "font-size:13px;font-weight:600;color:var(--text-primary);" });
            card.Children.Add(new Span(L($"sidebar.onboarding.preset_{key}_desc"))
                { Style = "font-size:12px;color:var(--text-secondary);white-space:pre-wrap;" });
            choices.Children.Add(card);
        }
        columns.Children.Add(choices);
        var preview = new Div { Style = "width:228px;flex-shrink:0;" };
        preview.Children.Add(new SidebarMiniPreviewControl { Snapshot = CreateSnapshot(), Version = _previewVersion });
        columns.Children.Add(preview);
        root.Children.Add(columns);
        var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;" };
        var cancelBtn = GlobalControls.Button(L("取消"), Cancel, "ghost", compact: true);
        cancelBtn.Attributes["data-role"] = "sidebar-guide-cancel";
        var start = GlobalControls.Button(L("sidebar.onboarding.btn_start"), () => Finish(false), "secondary", compact: true);
        start.Attributes["data-role"] = "sidebar-guide-start";
        var configure = GlobalControls.Button(L("sidebar.onboarding.btn_configure"), () => Finish(true), "primary", compact: true);
        configure.Attributes["data-role"] = "sidebar-guide-configure";
        footer.Children.Add(cancelBtn);
        footer.Children.Add(start);
        footer.Children.Add(configure);
        root.Children.Add(footer);
        return root;
    }
}
