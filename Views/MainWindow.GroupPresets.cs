using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class MainShellView
{
    private bool _openingGroupPreset;

    internal bool IsOpeningGroupPresetForTests => _openingGroupPreset;
    internal Task<TabGroupPreset?>? LastSaveGroupPresetTaskForTests { get; private set; }
    internal Task<bool>? LastOpenGroupPresetTaskForTests { get; private set; }
    internal Func<string, string, string, Task<string?>>? PresetNamePromptOverrideForTests { get; set; }
    internal Func<string, Task<bool>>? ConfirmReplacePresetOverrideForTests { get; set; }
    internal Func<string, bool>? CanRestorePresetFolderOverrideForTests { get; set; }

    private void RunSaveGroupPreset(TabGroupViewModel? group)
    {
        var task = SaveGroupPresetAsync(group);
        LastSaveGroupPresetTaskForTests = task;
        RunTask(task);
    }

    private void RunOpenGroupPreset(TabGroupPreset preset)
    {
        var task = OpenGroupPresetAsync(preset);
        LastOpenGroupPresetTaskForTests = task;
        RunTask(task);
    }

    internal Task<TabGroupPreset?> SaveActiveGroupPresetAsync()
        => SaveGroupPresetAsync(_vm.SelectedTab?.Group);

    internal async Task<TabGroupPreset?> SaveGroupPresetAsync(TabGroupViewModel? group)
    {
        var lifetimeToken = ShellLifetimeToken;
        var initial = await Dispatcher.UIThread.InvokeAsync<(ISettingsService? Settings, string? InitialName)>(() =>
        {
            if (group == null || !IsShellLifetimeActive(lifetimeToken) || !_vm.Groups.Contains(group))
                return (null, null);

            var svc = _shellSettings ?? _services.GetService<ISettingsService>();
            return svc == null ? (null, null) : (svc, group.Name);
        });
        if (initial.Settings == null || initial.InitialName == null)
            return null;

        var settings = initial.Settings;
        var name = await Dispatcher.UIThread.InvokeAsync<string?>(() => PromptGroupPresetNameAsync(
            initial.InitialName,
            FormatPresetText("tabs.preset.save", "保存当前工作组"),
            FormatPresetText("tabs.preset.name", "工作组名称")));
        if (string.IsNullOrWhiteSpace(name) || !IsShellLifetimeActive(lifetimeToken))
            return null;

        var trimmed = name.Trim();
        var firstCommit = await Dispatcher.UIThread.InvokeAsync<(TabGroupPreset? Saved, TabGroupPreset? ExistingToReplace, bool Done)>(() =>
        {
            if (!IsShellLifetimeActive(lifetimeToken) || !_vm.Groups.Contains(group!))
                return (null, null, true);

            var preset = CaptureGroupPresetSnapshot(group!, trimmed, existingId: null);
            if (preset == null)
            {
                ShowPresetError(FormatPresetText("tabs.preset.empty", "当前工作组没有可保存的文件夹页签"));
                return (null, null, true);
            }

            var existing = TabGroupPresets.Read(settings)
                .FirstOrDefault(item => SamePresetName(item.Name, trimmed));
            if (existing != null)
                return (null, existing, false);

            TabGroupPresets.Save(settings, preset);
            group!.PresetId = preset.Id;
            ShowPresetNotice(FormatPresetText("tabs.preset.saved", "已保存工作组预设"));
            Invalidate();
            return (preset, null, true);
        });

        if (firstCommit.Done)
            return firstCommit.Saved;

        var existingToReplace = firstCommit.ExistingToReplace!;
        var approved = await Dispatcher.UIThread.InvokeAsync<bool>(() => ConfirmReplaceGroupPresetAsync(trimmed));
        if (!approved || !IsShellLifetimeActive(lifetimeToken))
            return null;

        return await Dispatcher.UIThread.InvokeAsync<TabGroupPreset?>(() =>
        {
            if (!IsShellLifetimeActive(lifetimeToken) || !_vm.Groups.Contains(group!))
                return null;

            // A different window may have deleted or replaced the named preset while confirmation was open.
            var current = TabGroupPresets.Read(settings).FirstOrDefault(item => SamePresetName(item.Name, trimmed));
            if (current?.Id != existingToReplace.Id)
            {
                ShowPresetError(FormatPresetText("tabs.preset.name_taken", "预设已变化，请重新保存"));
                return null;
            }

            var refreshed = CaptureGroupPresetSnapshot(group!, trimmed, current.Id);
            if (refreshed == null)
            {
                ShowPresetError(FormatPresetText("tabs.preset.empty", "当前工作组没有可保存的文件夹页签"));
                return null;
            }

            TabGroupPresets.Save(settings, refreshed);
            group!.PresetId = refreshed.Id;
            ShowPresetNotice(FormatPresetText("tabs.preset.saved", "已保存工作组预设"));
            Invalidate();
            return refreshed;
        });
    }

    internal bool RenameGroupPreset(TabGroupPreset preset, string newName)
    {
        if (!IsShellLifetimeActive())
            return false;

        var settings = _shellSettings ?? _services.GetService<ISettingsService>();
        if (settings == null)
            return false;

        var trimmed = newName?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var presets = TabGroupPresets.Read(settings);
        if (presets.Any(item => item.Id != preset.Id && SamePresetName(item.Name, trimmed)))
        {
            ShowPresetError(FormatPresetText("tabs.preset.name_taken", "已存在同名工作组预设"));
            return false;
        }

        if (presets.FirstOrDefault(item => item.Id == preset.Id) is not { } current)
            return false;

        TabGroupPresets.Save(settings, current with { Name = trimmed });
        Invalidate();
        return true;
    }

    internal bool DeleteGroupPreset(TabGroupPreset preset)
    {
        if (!IsShellLifetimeActive())
            return false;

        var settings = _shellSettings ?? _services.GetService<ISettingsService>();
        if (settings == null)
            return false;

        TabGroupPresets.Delete(settings, preset.Id);
        Invalidate();
        return true;
    }

    internal async Task<bool> OpenGroupPresetAsync(TabGroupPreset preset)
    {
        var lifetimeToken = ShellLifetimeToken;
        var start = await Dispatcher.UIThread.InvokeAsync<(bool ShouldProceed, bool ImmediateResult)>(() =>
        {
            if (_openingGroupPreset || !IsShellLifetimeActive(lifetimeToken))
                return (false, false);

            if (preset?.Session?.Paths is not { Length: > 0 } || preset.Session.Groups is not { Length: > 0 })
            {
                ShowPresetError(FormatPresetText("tabs.preset.unavailable", "预设中的目录当前不可用"));
                return (false, false);
            }

            var existing = _vm.Groups.FirstOrDefault(group => group.PresetId == preset.Id
                || group.Id == preset.Session.Groups[0].Id);
            if (existing != null)
            {
                existing.PresetId = preset.Id;
                if (existing.IsCollapsed)
                    _vm.ToggleGroup(existing);
                _vm.ActivateGroup(existing);
                if (_vm.SelectedTab is { } cur)
                    SelectTabModel(cur);
                else
                    Invalidate();
                return (false, true);
            }

            _openingGroupPreset = true;
            if (IsMounted && _showGroupPresetsPopup)
                Invalidate();
            return (true, false);
        });

        if (!start.ShouldProceed)
            return start.ImmediateResult;

        try
        {
            // Validate off the UI thread; unavailable volumes must not alter the saved template.
            var validator = CanRestorePresetFolderOverrideForTests ?? TabGroupCoordinator.CanRestoreFolder;
            var session = await Task.Run(() => preset.CreateSession(validator)).ConfigureAwait(false);
            if (!IsShellLifetimeActive(lifetimeToken))
                return false;

            var totalPaths = preset.Session.Paths.Length;
            var prepare = await Dispatcher.UIThread.InvokeAsync<(System.Collections.Concurrent.ConcurrentQueue<Guid>? Queue, int PreparedCount, int PrepareFailedCount, bool Aborted)>(() =>
            {
                if (!IsShellLifetimeActive(lifetimeToken))
                    return (null, 0, 0, true);

                if (session == null || session.Paths.Length == 0)
                {
                    ShowPresetError(FormatPresetText("tabs.preset.unavailable", "预设中的目录当前不可用"));
                    return (null, 0, 0, true);
                }

                var ordered = PrepareRestoredFolderTabs(session, append: true);
                var preparedCount = ordered.Count;
                if (preparedCount == 0)
                {
                    ShowPresetError(FormatPresetText("tabs.preset.open_failed", "打开工作组预设失败"));
                    return (null, 0, 0, true);
                }

                var prepareFailedCount = Math.Max(0, session.Paths.Length - preparedCount);
                return (ordered, preparedCount, prepareFailedCount, false);
            });

            if (prepare.Aborted || prepare.Queue == null)
                return false;

            var loadResult = await LoadRestoredFolderTabsAsync(prepare.Queue).ConfigureAwait(false);
            if (loadResult.StoppedByOwner || !IsShellLifetimeActive(lifetimeToken))
                return false;

            var validationSkippedCount = Math.Max(0, totalPaths - session!.Paths.Length);
            var unavailableCount = validationSkippedCount + prepare.PrepareFailedCount + loadResult.FailedCount;
            var allPreparedFailedToLoad = loadResult.LoadedCount == 0
                && loadResult.CanceledCount == 0
                && loadResult.FailedCount > 0;

            return await Dispatcher.UIThread.InvokeAsync<bool>(() =>
            {
                if (!IsShellLifetimeActive(lifetimeToken))
                    return false;

                if (allPreparedFailedToLoad)
                {
                    ShowPresetError(FormatPresetText("tabs.preset.unavailable", "预设中的目录当前不可用"));
                    return false;
                }

                if (unavailableCount > 0)
                    ShowPresetNotice(FormatPresetText("tabs.preset.skipped", "已跳过 {0} 个无法访问的目录", unavailableCount));

                return true;
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Opening group preset failed: {ex}");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (IsShellLifetimeActive(lifetimeToken))
                    ShowPresetError(FormatPresetText("tabs.preset.open_failed", "打开工作组预设失败"));
            });
            return false;
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _openingGroupPreset = false;
                if (IsMounted && _showGroupPresetsPopup && IsShellLifetimeActive(lifetimeToken))
                    Invalidate();
            });
        }
    }

    private TabGroupPreset? CaptureGroupPresetSnapshot(TabGroupViewModel group, string trimmedName, Guid? existingId)
    {
        if (!_vm.Groups.Contains(group))
            return null;

        var savedGroup = _vm.CaptureGroups().FirstOrDefault(item => item.Id == group.Id);
        if (savedGroup == null)
            return null;

        var paths = _vm.Tabs.Select(tab =>
            tab.FileList.IsSearchMode || tab.FileList.IsArchiveView ? null : tab.FileList.CurrentPath);
        var viewStates = _vm.Tabs
            .Select((tab, i) => (tab, i))
            .ToDictionary(p => p.i, p => p.tab.FileList.CaptureTabViewState());
        var splitSidebarOpen = _vm.Tabs
            .Select((tab, i) => (tab, i))
            .ToDictionary(p => p.i, p => p.tab.IsSplitSidebarOpen);

        return TabGroupPreset.Capture(
            trimmedName,
            paths,
            savedGroup,
            id: existingId,
            viewStates: viewStates,
            splitSidebarOpen: splitSidebarOpen);
    }

    private Task<string?> PromptGroupPresetNameAsync(string initialName, string title, string placeholder)
    {
        if (PresetNamePromptOverrideForTests is { } testOverride)
            return testOverride(initialName, title, placeholder);

        return AwModalHost.ShowAsync<string>(title, close =>
        {
            var draft = initialName;
            var suppressNextEnter = false;
            return new Div
            {
                Style = "display:flex;flex-direction:column;gap:10px;padding:4px 0;",
                Children =
                {
                    new Input
                    {
                        Value = draft,
                        Placeholder = placeholder,
                        OnInput = e => draft = e.Value ?? string.Empty,
                        OnSubmit = _ =>
                        {
                            if (suppressNextEnter)
                            {
                                suppressNextEnter = false;
                                return;
                            }
                            close(draft);
                        },
                        OnKeyDown = ke =>
                        {
                            if (ke.Key == "Enter")
                            {
                                suppressNextEnter = true;
                                close(draft);
                            }
                            else if (ke.Key == "Escape")
                            {
                                close(null);
                            }
                        }
                    },
                    new Div
                    {
                        Style = "display:flex;justify-content:flex-end;gap:8px;",
                        Children =
                        {
                            GlobalControls.Button(FormatPresetText("取消", "取消"), () => close(null), "secondary", compact: true),
                            GlobalControls.Button(FormatPresetText("保存", "保存"), () => close(draft), "primary", compact: true)
                        }
                    }
                }
            };
        });
    }

    private Task<bool> ConfirmReplaceGroupPresetAsync(string name)
    {
        if (ConfirmReplacePresetOverrideForTests is { } testOverride)
            return testOverride(name);

        var title = FormatPresetText("tabs.preset.replace", "替换工作组预设");
        var message = FormatPresetText("tabs.preset.replace_message", "已存在名为“{0}”的工作组预设，是否替换？", name);
        var confirmLabel = FormatPresetText("tabs.preset.replace", "替换");
        var cancelLabel = FormatPresetText("取消", "取消");
        return AwCoreDialogs.ConfirmAsync(title, message, confirmLabel, cancelLabel, isDanger: false);
    }

    private static bool SamePresetName(string first, string second)
        => string.Equals(first, second, StringComparison.OrdinalIgnoreCase);

    private static string FormatPresetText(string key, string fallback, params object[] args)
    {
        var template = LocalizationText.Get(key);
        if (string.IsNullOrWhiteSpace(template) || string.Equals(template, key, StringComparison.Ordinal))
            template = fallback;
        return args.Length == 0 ? template : string.Format(template, args);
    }

    private static void ShowPresetNotice(string message)
        => ToastManager.Show(message, "info", 5000);

    private static void ShowPresetError(string message)
        => ToastManager.Show(message, "error", 5000);
}
