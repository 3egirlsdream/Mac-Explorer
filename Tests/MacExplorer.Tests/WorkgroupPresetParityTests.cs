using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class WorkgroupPresetParityTests : IDisposable
{
    private readonly IServiceProvider? _savedServices;
    private readonly FeatureAccessService? _savedFeatureAccess;
    private readonly Avalonia.Controls.Window? _savedMainWindow;
    private readonly Avalonia.Controls.Window[] _savedWindowList;
    private readonly Action<int>? _savedShutdownAction;
    private readonly bool _savedShuttingDown;
    private readonly bool _savedExplicitExit;
    private readonly bool _savedBrowserLifetimeActive;
    private readonly List<MainShellView> _shellsToClean = [];
    private readonly List<IServiceScope> _scopesToClean = [];
    private readonly List<ServiceProvider> _providersToClean = [];
    private readonly List<string> _temporaryFixtureRoots = [];

    public WorkgroupPresetParityTests()
    {
        _savedServices = App.Services;
        _savedFeatureAccess = FeatureAccess.Current;
        _savedMainWindow = App.DesktopLifetime.MainWindow;
        _savedWindowList = App.DesktopLifetime.WindowList.ToArray();
        _savedShutdownAction = App.DesktopLifetime.ShutdownAction;
        _savedShuttingDown = App.IsShuttingDown;
        _savedExplicitExit = App.IsExplicitExitRequested;
        _savedBrowserLifetimeActive = App.BrowserLifetimeActive;

        FeatureAccess.Current = null;
        App.DesktopLifetime.MainWindow = null;
        App.DesktopLifetime.WindowList.Clear();
        App.DesktopLifetime.ShutdownAction = null;
        App.IsShuttingDown = false;
        App.IsExplicitExitRequested = false;
        App.BrowserLifetimeActive = false;
        AwBrowserWindows.ResetForTests();
        App.ResetSessionStateForTests();
        ClearToasts();
    }

    public void Dispose()
    {
        ClearToasts();
        foreach (var shell in _shellsToClean)
        {
            try { shell.DisposeSessionForTests(); } catch { }
        }
        foreach (var scope in _scopesToClean)
        {
            try { scope.Dispose(); } catch { }
        }
        foreach (var provider in _providersToClean)
        {
            try { provider.Dispose(); } catch { }
        }

        App.ResetSessionStateForTests();
        AwBrowserWindows.ResetForTests();
        FeatureAccess.Current = _savedFeatureAccess;
        foreach (var root in _temporaryFixtureRoots)
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
        App.Services = _savedServices!;
        App.DesktopLifetime.WindowList.Clear();
        foreach (var w in _savedWindowList)
            App.DesktopLifetime.WindowList.Add(w);
        App.DesktopLifetime.MainWindow = _savedMainWindow;
        App.DesktopLifetime.ShutdownAction = _savedShutdownAction;
        App.IsShuttingDown = _savedShuttingDown;
        App.IsExplicitExitRequested = _savedExplicitExit;
        App.BrowserLifetimeActive = _savedBrowserLifetimeActive;
    }

    [Fact]
    public async Task TitlePopup_WithoutActiveGroup_DisablesSave_AndBlankOrCancelWritesNothing()
    {
        var dirA = FakeDir("no-group-a");
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirA]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirA);
        await shell.RestoredFolderTabsTask;

        // No active group: popup save button must be disabled and non-clickable.
        Assert.Null(shell.ViewModelForSession.SelectedTab?.Group);
        shell.SetGroupPresetsPopupOpenForTests(true);
        var popup = FindFirstComponent<GroupPresetsPopupView>(shell.BuildForTests());
        Assert.NotNull(popup);
        Assert.False(popup!.CanSaveCurrent);
        Assert.Null(popup.OnRequestSaveCurrent);

        var popupTree = popup.BuildForTests();
        var saveBtn = FindByAttribute(popupTree, "data-action", "save-workgroup-preset");
        Assert.NotNull(saveBtn);
        Assert.Equal("true", saveBtn!.Attributes["aria-disabled"]);
        Assert.Null(saveBtn.OnClick);

        var noGroupResult = await shell.SaveActiveGroupPresetAsync();
        Assert.Null(noGroupResult);
        Assert.Empty(TabGroupPresets.Read(settings));

        // Create active group, then cancel and submit whitespace: neither may write anything.
        var group = shell.ViewModelForSession.CreateGroup([shell.ViewModelForSession.Tabs[0]], "Work");
        shell.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>(null);
        Assert.Null(await shell.SaveGroupPresetAsync(group));
        Assert.Empty(TabGroupPresets.Read(settings));

        shell.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("   ");
        Assert.Null(await shell.SaveGroupPresetAsync(group));
        Assert.Empty(TabGroupPresets.Read(settings));
    }

    [Fact]
    public async Task TitlePopupAndGroupContextAction_UseSameNamedSaveWorkflow_AndPreserveViewStatesAndSplitSidebar()
    {
        var dirOther = FakeDir("save-other");
        var dirA = FakeDir("save-a");
        var dirB = FakeDir("save-b");
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirOther, dirA, dirB]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirOther);
        await shell.RestoredFolderTabsTask;

        var tabA = AddFolderTab(provider, shell);
        await tabA.FileList.NavigateToAsync(dirA);
        tabA.FileList.SetViewMode(ViewMode.Grid);
        tabA.FileList.GroupField = GroupField.Type;
        tabA.FileList.SetSort(SortField.Size, ascending: false);
        tabA.FileList.IsInfoPanelVisible = true;
        tabA.IsSplitSidebarOpen = false;

        var tabB = AddFolderTab(provider, shell);
        await tabB.FileList.NavigateToAsync(dirB);
        tabB.FileList.SetViewMode(ViewMode.Column);
        tabB.IsSplitSidebarOpen = true;

        var tabHome = AddFolderTab(provider, shell);
        await tabHome.FileList.NavigateToAsync(VirtualPath.Home);

        var group = shell.ViewModelForSession.CreateGroup([tabA, tabB, tabHome], "CoreWork");
        shell.ViewModelForSession.SelectedTab = tabB;
        shell.ViewModelForSession.SetPaneLayout(PaneLayout.TwoColumns);
        shell.ViewModelForSession.ActivatePane(tabB);

        var promptCalls = new List<string>();
        var nextPromptName = "FromTitlePopup";
        shell.PresetNamePromptOverrideForTests = (initial, _, _) =>
        {
            promptCalls.Add(initial);
            return Task.FromResult<string?>(nextPromptName);
        };

        // 1. Save via titlebar GroupPresetsPopupView button.
        shell.SetGroupPresetsPopupOpenForTests(true);
        var popup = FindFirstComponent<GroupPresetsPopupView>(shell.BuildForTests());
        Assert.NotNull(popup);
        Assert.True(popup!.CanSaveCurrent);
        Assert.Null(popup.Presets);
        Assert.Same(settings, popup.Settings);

        var saveBtn = FindByAttribute(popup.BuildForTests(), "data-action", "save-workgroup-preset");
        Assert.NotNull(saveBtn?.OnClick);
        saveBtn!.OnClick!.Invoke(CreatePointerEvent());

        Assert.NotNull(shell.LastSaveGroupPresetTaskForTests);
        var savedFromPopup = await shell.LastSaveGroupPresetTaskForTests!;
        Assert.NotNull(savedFromPopup);
        Assert.Equal("FromTitlePopup", savedFromPopup!.Name);
        Assert.Equal(savedFromPopup.Id, group.PresetId);
        Assert.Equal([dirA, dirB], savedFromPopup.Session.Paths);
        Assert.Equal(ViewMode.Grid, savedFromPopup.Session.ViewStates[0].ViewMode);
        Assert.Equal(GroupField.Type, savedFromPopup.Session.ViewStates[0].GroupField);
        Assert.Equal(SortField.Size, savedFromPopup.Session.ViewStates[0].Preferences.Sort);
        Assert.False(savedFromPopup.Session.ViewStates[0].Preferences.Ascending);
        Assert.True(savedFromPopup.Session.ViewStates[0].Preferences.InfoPanel);
        Assert.Equal(ViewMode.Column, savedFromPopup.Session.ViewStates[1].ViewMode);
        Assert.False(savedFromPopup.Session.SplitSidebarOpen[0]);
        Assert.True(savedFromPopup.Session.SplitSidebarOpen[1]);

        // 2. Save via group context menu action (must invoke the same named save workflow).
        nextPromptName = "FromGroupContext";
        var menuEntries = shell.BuildTabGroupContextMenuEntriesForTests(group);
        var saveMenuEntry = Assert.Single(menuEntries, e =>
            e.Label.Contains("预设", StringComparison.Ordinal)
            || e.Label.Contains("保存", StringComparison.Ordinal)
            || e.Label.Contains("Preset", StringComparison.OrdinalIgnoreCase)
            || e.Label.Contains("Save", StringComparison.OrdinalIgnoreCase));
        saveMenuEntry.OnClick();

        Assert.NotNull(shell.LastSaveGroupPresetTaskForTests);
        var savedFromContext = await shell.LastSaveGroupPresetTaskForTests!;
        Assert.NotNull(savedFromContext);
        Assert.Equal("FromGroupContext", savedFromContext!.Name);
        Assert.Equal([dirA, dirB], savedFromContext.Session.Paths);
        Assert.False(savedFromContext.Session.SplitSidebarOpen[0]);
        Assert.True(savedFromContext.Session.SplitSidebarOpen[1]);
        Assert.Equal(ViewMode.Grid, savedFromContext.Session.ViewStates[0].ViewMode);
        Assert.Equal(ViewMode.Column, savedFromContext.Session.ViewStates[1].ViewMode);
        Assert.Equal(["CoreWork", "CoreWork"], promptCalls);
        Assert.Equal(2, TabGroupPresets.Read(settings).Length);
    }

    [Fact]
    public async Task SavePreset_ExistingNameOrdinalIgnoreCase_RequiresExplicitReplaceConfirmation_AndPreservesOriginalIdOnlyWhenApproved()
    {
        var dirA = FakeDir("replace-a");
        var dirB = FakeDir("replace-b");
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirA, dirB]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirA);
        await shell.RestoredFolderTabsTask;
        var tabA = shell.ViewModelForSession.Tabs[0];
        var group = shell.ViewModelForSession.CreateGroup([tabA], "DevSpace");
        shell.ViewModelForSession.SelectedTab = tabA;

        shell.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("DevSpace");
        var original = await shell.SaveGroupPresetAsync(group);
        Assert.NotNull(original);
        var originalId = original!.Id;

        // Add second tab to group and attempt saving under different casing ("devspace").
        var tabB = AddFolderTab(provider, shell);
        await tabB.FileList.NavigateToAsync(dirB);
        tabB.IsSplitSidebarOpen = true;
        shell.ViewModelForSession.MoveTabToGroup(tabB, group);

        var confirmPrompts = new List<string>();
        shell.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("devspace");
        shell.ConfirmReplacePresetOverrideForTests = name =>
        {
            confirmPrompts.Add(name);
            return Task.FromResult(false);
        };

        // Rejected replace: no write, original preset intact.
        var rejected = await shell.SaveGroupPresetAsync(group);
        Assert.Null(rejected);
        Assert.Equal(["devspace"], confirmPrompts);
        var afterReject = Assert.Single(TabGroupPresets.Read(settings));
        Assert.Equal(originalId, afterReject.Id);
        Assert.Equal("DevSpace", afterReject.Name);
        Assert.Equal([dirA], afterReject.Session.Paths);

        // Approved replace: preserves exact original preset ID and updates content.
        shell.ConfirmReplacePresetOverrideForTests = name =>
        {
            confirmPrompts.Add(name);
            return Task.FromResult(true);
        };

        var approved = await shell.SaveGroupPresetAsync(group);
        Assert.NotNull(approved);
        Assert.Equal(["devspace", "devspace"], confirmPrompts);
        Assert.Equal(originalId, approved!.Id);
        Assert.Equal(originalId, group.PresetId);

        var afterApprove = Assert.Single(TabGroupPresets.Read(settings));
        Assert.Equal(originalId, afterApprove.Id);
        Assert.Equal("devspace", afterApprove.Name);
        Assert.Equal([dirA, dirB], afterApprove.Session.Paths);
        Assert.True(afterApprove.Session.SplitSidebarOpen[1]);
    }

    [Fact]
    public async Task SavePreset_GroupRemovedDuringAsyncPromptOrReplaceConfirm_AbortsWithoutWriting()
    {
        var dirA = FakeDir("alive-a");
        var dirB = FakeDir("alive-b");
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirA, dirB]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirA);
        await shell.RestoredFolderTabsTask;

        // Case 1: group ungrouped while name prompt is open -> must NOT write.
        var group1 = shell.ViewModelForSession.CreateGroup([shell.ViewModelForSession.Tabs[0]], "Transient");
        var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.PresetNamePromptOverrideForTests = (_, _, _) => promptTcs.Task;

        var pendingSave1 = shell.SaveGroupPresetAsync(group1);
        shell.ViewModelForSession.Ungroup(group1);
        promptTcs.SetResult("ShouldNotSave");

        Assert.Null(await pendingSave1);
        Assert.Empty(TabGroupPresets.Read(settings));

        // Case 2: group ungrouped while replace confirmation is open -> must NOT overwrite existing preset.
        var existing = CreatePreset("Existing", [dirA]);
        TabGroupPresets.Save(settings, existing);

        var tabB = AddFolderTab(provider, shell);
        await tabB.FileList.NavigateToAsync(dirB);
        var group2 = shell.ViewModelForSession.CreateGroup([tabB], "Existing");
        shell.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("existing");
        var confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.ConfirmReplacePresetOverrideForTests = _ => confirmTcs.Task;

        var pendingSave2 = shell.SaveGroupPresetAsync(group2);
        shell.ViewModelForSession.Ungroup(group2);
        confirmTcs.SetResult(true);

        Assert.Null(await pendingSave2);
        var stored = Assert.Single(TabGroupPresets.Read(settings));
        Assert.Equal(existing.Id, stored.Id);
        Assert.Equal([dirA], stored.Session.Paths);
    }

    [Fact]
    public void GroupPresetsPopup_ReflectsLiveSettingsUpdates_GuardsDuplicateRename_ConfirmsDeleteAndReplace()
    {
        var dirA = FakeDir("popup-a");
        var dirB = FakeDir("popup-b");
        var settings = new InMemorySettingsService();

        var popup = new GroupPresetsPopupView
        {
            Settings = settings,
            Presets = null,
            CurrentTabPaths = [dirB],
            CanSaveCurrent = true
        };

        var alpha = CreatePreset("Alpha", [dirA]);
        TabGroupPresets.Save(settings, alpha);

        // Live settings read (no stale preset list): adding Beta appears immediately on rebuild.
        Assert.NotNull(FindByAttribute(popup.BuildForTests(), "data-preset-name", "Alpha"));
        var beta = CreatePreset("Beta", [dirB]);
        TabGroupPresets.Save(settings, beta);
        Assert.NotNull(FindByAttribute(popup.BuildForTests(), "data-preset-name", "Beta"));

        // Duplicate rename guard (OrdinalIgnoreCase): renaming Alpha -> "beta" is rejected.
        popup.SetHoveredPresetForTests(alpha.Id);
        var renameBtn = FindByAttribute(popup.BuildForTests(), "data-action", "rename-preset");
        Assert.NotNull(renameBtn?.OnClick);
        renameBtn!.OnClick!.Invoke(CreatePointerEvent());

        popup.SetRenameDraftForTests("beta");
        var commitRenameBtn = FindByAttribute(popup.BuildForTests(), "data-action", "commit-rename-preset");
        Assert.NotNull(commitRenameBtn?.OnClick);
        commitRenameBtn!.OnClick!.Invoke(CreatePointerEvent());
        Assert.NotNull(popup.ErrorMessageForTests);
        Assert.Equal("Alpha", TabGroupPresets.Read(settings).Single(p => p.Id == alpha.Id).Name);

        // Blank rename rejected.
        popup.SetRenameDraftForTests("   ");
        FindByAttribute(popup.BuildForTests(), "data-action", "commit-rename-preset")!.OnClick!.Invoke(CreatePointerEvent());
        Assert.NotNull(popup.ErrorMessageForTests);
        Assert.Equal("Alpha", TabGroupPresets.Read(settings).Single(p => p.Id == alpha.Id).Name);

        // Valid rename updates preset preserving ID.
        popup.SetRenameDraftForTests("AlphaTwo");
        FindByAttribute(popup.BuildForTests(), "data-action", "commit-rename-preset")!.OnClick!.Invoke(CreatePointerEvent());
        Assert.Null(popup.ErrorMessageForTests);
        Assert.Equal("AlphaTwo", TabGroupPresets.Read(settings).Single(p => p.Id == alpha.Id).Name);

        // Delete requires explicit confirmation (cancel keeps preset; confirm deletes it).
        popup.SetHoveredPresetForTests(beta.Id);
        FindByAttribute(popup.BuildForTests(), "data-action", "delete-preset")!.OnClick!.Invoke(CreatePointerEvent());
        Assert.Equal(2, TabGroupPresets.Read(settings).Length);
        FindByAttribute(popup.BuildForTests(), "data-action", "cancel-delete-preset")!.OnClick!.Invoke(CreatePointerEvent());
        Assert.Equal(2, TabGroupPresets.Read(settings).Length);

        FindByAttribute(popup.BuildForTests(), "data-action", "delete-preset")!.OnClick!.Invoke(CreatePointerEvent());
        FindByAttribute(popup.BuildForTests(), "data-action", "confirm-delete-preset")!.OnClick!.Invoke(CreatePointerEvent());
        var remaining = Assert.Single(TabGroupPresets.Read(settings));
        Assert.Equal(alpha.Id, remaining.Id);
        Assert.Null(FindByAttribute(popup.BuildForTests(), "data-preset-name", "Beta"));

        // Standalone inline save with existing OrdinalIgnoreCase name requires explicit replace confirmation.
        FindByAttribute(popup.BuildForTests(), "data-action", "save-workgroup-preset")!.OnClick!.Invoke(CreatePointerEvent());
        popup.SetNewNameDraftForTests("alphatwo");
        FindByAttribute(popup.BuildForTests(), "data-action", "commit-save")!.OnClick!.Invoke(CreatePointerEvent());

        var replacePrompt = FindByAttribute(popup.BuildForTests(), "data-replace-confirm", "true");
        Assert.NotNull(replacePrompt);
        Assert.Equal("alphatwo", popup.PendingReplaceNameForTests);
        // Not written before confirmation!
        Assert.Equal([dirA], TabGroupPresets.Read(settings).Single(p => p.Id == alpha.Id).Session.Paths);

        // Cancel replace leaves original untouched.
        FindByAttribute(popup.BuildForTests(), "data-action", "cancel-replace")!.OnClick!.Invoke(CreatePointerEvent());
        Assert.Null(popup.PendingReplaceNameForTests);
        Assert.Equal([dirA], TabGroupPresets.Read(settings).Single(p => p.Id == alpha.Id).Session.Paths);

        // Re-submit and explicitly confirm replace: preserves original alpha.Id and updates paths.
        FindByAttribute(popup.BuildForTests(), "data-action", "commit-save")!.OnClick!.Invoke(CreatePointerEvent());
        FindByAttribute(popup.BuildForTests(), "data-action", "confirm-replace")!.OnClick!.Invoke(CreatePointerEvent());
        var replaced = Assert.Single(TabGroupPresets.Read(settings));
        Assert.Equal(alpha.Id, replaced.Id);
        Assert.Equal("alphatwo", replaced.Name);
        Assert.Equal([dirB], replaced.Session.Paths);
    }

    [Fact]
    public async Task HomeDashboard_RenderDoesNotCheckPathsSynchronously_AndFailedApplyEmitsNoFalseSuccess()
    {
        var missingDir = FakeDir("home-missing-dir");
        var startDir = FakeDir("home-start-dir");
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([startDir]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var preset = CreatePreset("MissingPreset", [missingDir]);
        TabGroupPresets.Save(settings, preset);

        var shell = CreateShell(provider, initialPath: startDir);
        await shell.RestoredFolderTabsTask;
        var validatorCalls = 0;
        shell.CanRestorePresetFolderOverrideForTests = _ =>
        {
            Interlocked.Increment(ref validatorCalls);
            return false;
        };

        var homeValidatorCalls = 0;
        var home = new HomeDashboardView(
            shell.ViewModelForSession.FileList,
            provider,
            _ => { },
            _ => { })
        {
            OnApplyPreset = p => _ = RunShellOpenAndTrack(shell, p),
            CanRestorePresetFolderOverrideForTests = _ =>
            {
                Interlocked.Increment(ref homeValidatorCalls);
                return false;
            }
        };
        home.ReloadPresetsForTests();
        home.SetWorkgroupsPopoverOpenForTests(true);

        // Render both workgroups strip and workgroups popover: zero synchronous path checks!
        var homeTree = home.BuildForTests();
        Assert.Equal(0, validatorCalls);
        Assert.Equal(0, homeValidatorCalls);

        // Clicking a preset card whose paths are all missing must NOT show a false success toast.
        ClearToasts();
        var card = FindByAttribute(homeTree, "data-home-preset-id", preset.Id.ToString("N"));
        var popoverRow = FindByAttribute(homeTree, "data-home-popover-preset-id", preset.Id.ToString("N"));
        Assert.NotNull(card?.OnClick);
        Assert.NotNull(popoverRow?.OnClick);
        card!.OnClick!.Invoke(CreatePointerEvent());

        Assert.NotNull(shell.LastOpenGroupPresetTaskForTests);
        var applied = await shell.LastOpenGroupPresetTaskForTests!;
        Assert.False(applied);
        Assert.True(validatorCalls > 0);

        var toasts = ToastManager.Snapshot();
        Assert.DoesNotContain(toasts, t => t.Kind is "success" or "info" || t.Message.Contains("已应用工作组", StringComparison.Ordinal));
        Assert.Contains(toasts, t => t.Kind == "error");
    }

    [Fact]
    public async Task ApplyPreset_ExistingPresetGroup_ExpandsAndFocusesWithoutDuplicating()
    {
        var dirs = CreateTempFixtureDirs("focus", "start", "a", "b");
        var (dirStart, dirA, dirB) = (dirs[0], dirs[1], dirs[2]);
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirStart, dirA, dirB]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirStart);
        await shell.RestoredFolderTabsTask;

        var validatorCalls = 0;
        shell.CanRestorePresetFolderOverrideForTests = p =>
        {
            Interlocked.Increment(ref validatorCalls);
            return fakeFs.AccessibleDirectories.Contains(p);
        };

        var preset = CreatePreset("FocusGroup", [dirA, dirB], selectedIndex: 1);
        Assert.True(await shell.OpenGroupPresetAsync(preset));
        Assert.Equal(3, shell.ViewModelForSession.Tabs.Count);
        var restoredGroup = Assert.Single(shell.ViewModelForSession.Groups);
        Assert.Equal(preset.Id, restoredGroup.PresetId);
        Assert.False(restoredGroup.IsCollapsed);

        // Collapse the group and switch selection back to the original ungrouped tab.
        shell.ViewModelForSession.ToggleGroup(restoredGroup);
        Assert.True(restoredGroup.IsCollapsed);
        shell.ViewModelForSession.SelectedTab = shell.ViewModelForSession.Tabs[0];

        var callsBeforeReapply = validatorCalls;
        Assert.True(await shell.OpenGroupPresetAsync(preset));

        // Existing group is expanded & focused with zero duplicate tabs or groups and zero re-validation.
        Assert.False(restoredGroup.IsCollapsed);
        Assert.Same(restoredGroup, shell.ViewModelForSession.SelectedTab?.Group);
        Assert.Equal(3, shell.ViewModelForSession.Tabs.Count);
        Assert.Single(shell.ViewModelForSession.Groups);
        Assert.Equal(callsBeforeReapply, validatorCalls);
    }

    [Fact]
    public async Task ApplyPreset_ValidatesOffCallerThread_AppendsPreservingViewStateAndSidebar_NoGlobalDrift_AndBoundedLoadingTwo()
    {
        // Production loading checks Directory.Exists before streaming the fake provider.
        var fixtureRoot = Directory.CreateTempSubdirectory("fkfinder-workgroup-").FullName;
        _temporaryFixtureRoots.Add(fixtureRoot);
        var dirExisting = Directory.CreateDirectory(Path.Combine(fixtureRoot, "append-existing")).FullName;
        var dirs = Enumerable.Range(1, 5).Select(i => Directory.CreateDirectory(Path.Combine(fixtureRoot, $"append-tab-{i}")).FullName).ToArray();
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirExisting, .. dirs]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirExisting);
        await shell.RestoredFolderTabsTask;

        // Explicitly close global single sidebar; preset carries SidebarOpen = true to prove zero global drift.
        SetSingleSidebarOpen(shell, open: false);
        Assert.False(shell.IsSingleSidebarOpenForSession);

        var viewStates = new Dictionary<int, FolderTabViewState>
        {
            [0] = new(ViewMode.Grid, GroupField.Type, new DirectoryPreferences(SortField.Size, false, SortPriority.Folders, [260, 120], false, false, true, ViewMode: ViewMode.Grid, GroupField: GroupField.Type)),
            [1] = new(ViewMode.Column, GroupField.None, new DirectoryPreferences(SortField.Name, true, SortPriority.Folders, [240, 120], false, false, false, ViewMode: ViewMode.Column, GroupField: GroupField.None)),
            [2] = new(ViewMode.Tree, GroupField.Modified, new DirectoryPreferences(SortField.Modified, false, SortPriority.None, [280, 120], true, false, false, ViewMode: ViewMode.Tree, GroupField: GroupField.Modified)),
            [3] = new(ViewMode.Gallery, GroupField.None, new DirectoryPreferences(SortField.Name, true, SortPriority.Folders, [240, 120], false, false, false, ViewMode: ViewMode.Gallery, GroupField: GroupField.None)),
            [4] = new(ViewMode.List, GroupField.None, new DirectoryPreferences(SortField.Name, true, SortPriority.Folders, [240, 120], false, false, false, ViewMode: ViewMode.List, GroupField: GroupField.None))
        };
        var splitSidebar = new Dictionary<int, bool>
        {
            [0] = true,
            [1] = false,
            [2] = true,
            [3] = false,
            [4] = true
        };
        var groupSession = new FolderTabGroupSession(
            Guid.NewGuid(),
            "BoundedSplit",
            ColorIndex: 2,
            IsCollapsed: false,
            TabIndices: [0, 1, 2, 3, 4],
            Layout: PaneLayout.TwoColumns,
            PaneIndices: [0, 1],
            SelectedIndex: 1,
            ActivePaneSlotIndex: 1);
        var rawPreset = TabGroupPreset.Capture("BoundedSplit", dirs, groupSession, viewStates: viewStates, splitSidebarOpen: splitSidebar)!;
        var presetWithSidebarFlag = rawPreset with { Session = rawPreset.Session with { SidebarOpen = true } };

        var callerThreadId = Environment.CurrentManagedThreadId;
        var validationRanOnPoolThread = false;
        shell.CanRestorePresetFolderOverrideForTests = path =>
        {
            if (Thread.CurrentThread.IsThreadPoolThread || Environment.CurrentManagedThreadId != callerThreadId)
                validationRanOnPoolThread = true;
            return fakeFs.AccessibleDirectories.Contains(path);
        };

        var activeLoads = 0;
        var maxConcurrentLoads = 0;
        var totalLoads = 0;
        var reachedTwo = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        fakeFs.OnBeforeLoadDirectoryAsync = async (path, ct) =>
        {
            if (!dirs.Contains(path, StringComparer.Ordinal))
                return;
            var current = Interlocked.Increment(ref activeLoads);
            int prevMax;
            do
            {
                prevMax = Volatile.Read(ref maxConcurrentLoads);
                if (current <= prevMax) break;
            } while (Interlocked.CompareExchange(ref maxConcurrentLoads, current, prevMax) != prevMax);

            if (current >= 2)
                reachedTwo.TrySetResult();

            try
            {
                await releaseGate.Task.WaitAsync(ct);
            }
            finally
            {
                Interlocked.Increment(ref totalLoads);
                Interlocked.Decrement(ref activeLoads);
            }
        };

        var openTask = shell.OpenGroupPresetAsync(presetWithSidebarFlag);
        await reachedTwo.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(50);
        // Bounded concurrency must stay <= 2 while all 5 tabs are queued.
        Assert.Equal(2, Volatile.Read(ref maxConcurrentLoads));
        Assert.Equal(2, Volatile.Read(ref activeLoads));

        releaseGate.TrySetResult();
        Assert.True(await openTask);

        Assert.True(validationRanOnPoolThread);
        Assert.Equal(2, Volatile.Read(ref maxConcurrentLoads));
        Assert.Equal(5, Volatile.Read(ref totalLoads));

        // Append mode: existing tab stays untouched at index 0; 5 preset tabs appended in new expanded group.
        var vm = shell.ViewModelForSession;
        Assert.Equal(6, vm.Tabs.Count);
        Assert.Equal(dirExisting, vm.Tabs[0].FileList.CurrentPath);
        Assert.Null(vm.Tabs[0].Group);
        Assert.Equal(dirs, vm.Tabs.Skip(1).Select(t => t.FileList.CurrentPath).ToArray());

        var restoredGroup = Assert.Single(vm.Groups);
        Assert.Equal(presetWithSidebarFlag.Id, restoredGroup.PresetId);
        Assert.False(restoredGroup.IsCollapsed);
        Assert.Equal(PaneLayout.TwoColumns, vm.PaneLayout);
        Assert.Same(vm.Tabs[2], vm.SelectedTab);

        // View states & per-tab split sidebar preserved.
        Assert.Equal(ViewMode.Grid, vm.Tabs[1].FileList.ViewMode);
        Assert.Equal(GroupField.Type, vm.Tabs[1].FileList.GroupField);
        Assert.Equal(SortField.Size, vm.Tabs[1].FileList.SortField);
        Assert.False(vm.Tabs[1].FileList.SortAscending);
        Assert.True(vm.Tabs[1].FileList.IsInfoPanelVisible);
        Assert.Equal(ViewMode.Column, vm.Tabs[2].FileList.ViewMode);
        Assert.Equal(ViewMode.Tree, vm.Tabs[3].FileList.ViewMode);
        Assert.Equal(ViewMode.Gallery, vm.Tabs[4].FileList.ViewMode);
        Assert.Equal(ViewMode.List, vm.Tabs[5].FileList.ViewMode);

        Assert.True(vm.Tabs[1].IsSplitSidebarOpen);
        Assert.False(vm.Tabs[2].IsSplitSidebarOpen);
        Assert.True(vm.Tabs[3].IsSplitSidebarOpen);
        Assert.False(vm.Tabs[4].IsSplitSidebarOpen);
        Assert.True(vm.Tabs[5].IsSplitSidebarOpen);

        // No global sidebar drift!
        Assert.False(shell.IsSingleSidebarOpenForSession);
    }

    [Fact]
    public async Task ApplyPreset_PartialSkippedFeedback_AllMissing_Exception_ReentryAndClosingGuards()
    {
        var dirs = CreateTempFixtureDirs("edge", "start", "ok-1", "ok-2", "guard");
        var (dirStart, dirOk1, dirOk2, dirGuard) = (dirs[0], dirs[1], dirs[2], dirs[3]);
        var dirBad1 = FakeDir("edge-bad-1");
        var dirBad2 = FakeDir("edge-bad-2");

        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirStart, dirOk1, dirOk2, dirGuard]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        var shell = CreateShell(provider, initialPath: dirStart);
        await shell.RestoredFolderTabsTask;

        // 1. Partial inaccessible feedback: 2 of 4 missing -> appends 2 valid tabs and reports skipped count "2".
        ClearToasts();
        shell.CanRestorePresetFolderOverrideForTests = p => fakeFs.AccessibleDirectories.Contains(p);
        var partialPreset = CreatePreset("Partial", [dirOk1, dirBad1, dirOk2, dirBad2]);
        Assert.True(await shell.OpenGroupPresetAsync(partialPreset));
        Assert.Equal(3, shell.ViewModelForSession.Tabs.Count);
        Assert.Equal([dirOk1, dirOk2], shell.ViewModelForSession.Tabs.Skip(1).Select(t => t.FileList.CurrentPath).ToArray());
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "info" && t.Message.Contains("2", StringComparison.Ordinal));

        // 2. All missing: error toast, zero tabs/groups appended.
        ClearToasts();
        var allMissing = CreatePreset("AllMissing", [dirBad1, dirBad2]);
        Assert.False(await shell.OpenGroupPresetAsync(allMissing));
        Assert.Equal(3, shell.ViewModelForSession.Tabs.Count);
        Assert.Single(shell.ViewModelForSession.Groups);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");

        // 3. Validator exception: error toast, zero tabs/groups appended, re-entry flag cleanly reset.
        ClearToasts();
        shell.CanRestorePresetFolderOverrideForTests = _ => throw new IOException("simulated volume probe failure");
        var throwingPreset = CreatePreset("Throwing", [dirGuard]);
        Assert.False(await shell.OpenGroupPresetAsync(throwingPreset));
        Assert.False(shell.IsOpeningGroupPresetForTests);
        Assert.Equal(3, shell.ViewModelForSession.Tabs.Count);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");

        // 4. Re-entry guard: second concurrent apply while first is validating returns false immediately.
        var enteredValidation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CanRestorePresetFolderOverrideForTests = p =>
        {
            enteredValidation.TrySetResult();
            return releaseValidation.Task.GetAwaiter().GetResult() && fakeFs.AccessibleDirectories.Contains(p);
        };

        var reentryPreset = CreatePreset("Reentry", [dirGuard]);
        var firstOpen = shell.OpenGroupPresetAsync(reentryPreset);
        await enteredValidation.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(shell.IsOpeningGroupPresetForTests);

        var secondOpen = await shell.OpenGroupPresetAsync(reentryPreset);
        Assert.False(secondOpen);

        releaseValidation.TrySetResult(true);
        Assert.True(await firstOpen);
        Assert.False(shell.IsOpeningGroupPresetForTests);
        Assert.Equal(4, shell.ViewModelForSession.Tabs.Count);
        Assert.Equal(2, shell.ViewModelForSession.Groups.Count);

        // 5. Owner closing guard: closing shell mid-validation aborts without appending tabs or showing error toast.
        ClearToasts();
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CanRestorePresetFolderOverrideForTests = p =>
        {
            closeEntered.TrySetResult();
            return closeRelease.Task.GetAwaiter().GetResult() && fakeFs.AccessibleDirectories.Contains(p);
        };

        var closingPreset = CreatePreset("Closing", [dirOk1]);
        var closingOpen = shell.OpenGroupPresetAsync(closingPreset);
        await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        shell.HandleWindowClosingForSession(cancelled: false, hiddenForTray: false, settings);
        closeRelease.TrySetResult(true);

        Assert.False(await closingOpen);
        Assert.False(shell.IsOpeningGroupPresetForTests);
        Assert.Equal(4, shell.ViewModelForSession.Tabs.Count);
        Assert.Equal(2, shell.ViewModelForSession.Groups.Count);
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "error");
    }

    [Fact]
    public async Task DirectOnUnmount_WithIsClosingFalse_AbortsDelayedSaveAndOpenWithoutMutationsOrStaleToasts()
    {
        var dirs = CreateTempFixtureDirs("unmount", "start", "a", "b");
        var (dirStart, dirA, dirB) = (dirs[0], dirs[1], dirs[2]);

        // 1. Save delayed on name prompt: direct OnUnmount (IsClosingForSession == false) must abort without writing or toasting.
        ClearToasts();
        var settings1 = new InMemorySettingsService();
        var fakeFs1 = new FakeFileService([dirStart, dirA]);
        var provider1 = CreateTestServices(settings1, fakeFs1);
        App.Services = provider1;

        var shell1 = CreateShell(provider1, initialPath: dirA);
        await shell1.RestoredFolderTabsTask;
        var group1 = shell1.ViewModelForSession.CreateGroup([shell1.ViewModelForSession.Tabs[0]], "UnmountPrompt");

        var promptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell1.PresetNamePromptOverrideForTests = (_, _, _) => promptTcs.Task;
        var pendingSave1 = shell1.SaveGroupPresetAsync(group1);

        Assert.False(shell1.IsClosingForSession);
        shell1.UnmountForTests();
        Assert.False(shell1.IsClosingForSession);

        promptTcs.SetResult("ShouldNotWriteAfterUnmount");
        Assert.Null(await pendingSave1);
        Assert.Empty(TabGroupPresets.Read(settings1));
        Assert.Null(group1.PresetId);
        Assert.Empty(ToastManager.Snapshot());

        // 2. Save delayed on replace confirmation: direct OnUnmount must not overwrite existing preset or emit toast.
        ClearToasts();
        var settings2 = new InMemorySettingsService();
        var existing = CreatePreset("ReplaceAfterUnmount", [dirA]);
        TabGroupPresets.Save(settings2, existing);

        var fakeFs2 = new FakeFileService([dirStart, dirA, dirB]);
        var provider2 = CreateTestServices(settings2, fakeFs2);
        App.Services = provider2;

        var shell2 = CreateShell(provider2, initialPath: dirB);
        await shell2.RestoredFolderTabsTask;
        var group2 = shell2.ViewModelForSession.CreateGroup([shell2.ViewModelForSession.Tabs[0]], "ReplaceAfterUnmount");

        var confirmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell2.PresetNamePromptOverrideForTests = (_, _, _) => Task.FromResult<string?>("replaceafterunmount");
        shell2.ConfirmReplacePresetOverrideForTests = _ =>
        {
            confirmEntered.TrySetResult();
            return confirmTcs.Task;
        };

        var pendingSave2 = shell2.SaveGroupPresetAsync(group2);
        await confirmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(shell2.IsClosingForSession);
        shell2.UnmountForTests();
        Assert.False(shell2.IsClosingForSession);

        confirmTcs.SetResult(true);
        Assert.Null(await pendingSave2);
        var preserved = Assert.Single(TabGroupPresets.Read(settings2));
        Assert.Equal(existing.Id, preserved.Id);
        Assert.Equal([dirA], preserved.Session.Paths);
        Assert.Null(group2.PresetId);
        Assert.Empty(ToastManager.Snapshot());

        // 3. Open delayed on off-thread validation: direct OnUnmount must not create tabs/scopes/groups or emit toast.
        ClearToasts();
        var settings3 = new InMemorySettingsService();
        var fakeFs3 = new FakeFileService([dirStart, dirA, dirB]);
        var provider3 = CreateTestServices(settings3, fakeFs3);
        App.Services = provider3;

        var shell3 = CreateShell(provider3, initialPath: dirStart);
        await shell3.RestoredFolderTabsTask;

        var validationEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validationRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell3.CanRestorePresetFolderOverrideForTests = path =>
        {
            validationEntered.TrySetResult();
            return validationRelease.Task.GetAwaiter().GetResult() && fakeFs3.AccessibleDirectories.Contains(path);
        };

        var openPreset = CreatePreset("OpenAfterUnmount", [dirA, dirB]);
        var tabsBefore = shell3.ViewModelForSession.Tabs.Count;
        var groupsBefore = shell3.ViewModelForSession.Groups.Count;
        var pendingOpen = shell3.OpenGroupPresetAsync(openPreset);
        await validationEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(shell3.IsClosingForSession);
        shell3.UnmountForTests();
        Assert.False(shell3.IsClosingForSession);

        validationRelease.TrySetResult(true);
        Assert.False(await pendingOpen);
        Assert.False(shell3.IsOpeningGroupPresetForTests);
        Assert.Equal(tabsBefore, shell3.ViewModelForSession.Tabs.Count);
        Assert.Equal(groupsBefore, shell3.ViewModelForSession.Groups.Count);
        Assert.Equal(0, shell3.TabScopeCountForTests);
        Assert.Empty(ToastManager.Snapshot());

        // 4. Open delayed during in-flight directory load: direct OnUnmount must abort cleanly with zero stale toast.
        ClearToasts();
        var settings4 = new InMemorySettingsService();
        var loadEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loadRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fakeFs4 = new FakeFileService([dirStart, dirA])
        {
            OnBeforeLoadDirectoryAsync = async (path, ct) =>
            {
                if (path == dirA)
                {
                    loadEntered.TrySetResult();
                    await loadRelease.Task.WaitAsync(ct);
                }
            }
        };
        var provider4 = CreateTestServices(settings4, fakeFs4);
        App.Services = provider4;

        var shell4 = CreateShell(provider4, initialPath: dirStart);
        await shell4.RestoredFolderTabsTask;
        shell4.CanRestorePresetFolderOverrideForTests = p => fakeFs4.AccessibleDirectories.Contains(p);

        var partialLoadPreset = CreatePreset("LoadUnmount", [dirA, FakeDir("unmount-missing")]);
        var pendingLoadOpen = shell4.OpenGroupPresetAsync(partialLoadPreset);
        await loadEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(shell4.IsClosingForSession);
        shell4.UnmountForTests();
        Assert.False(shell4.IsClosingForSession);

        loadRelease.TrySetResult();
        Assert.False(await pendingLoadOpen);
        Assert.False(shell4.IsOpeningGroupPresetForTests);
        Assert.Empty(ToastManager.Snapshot());
    }

    [Fact]
    public async Task SaveAndOpenPreset_OffThreadModalAndValidator_MarshalMutationsToUiDispatcherWithoutBlockingUi()
    {
        var dirs = CreateTempFixtureDirs("dispatch", "start", "a", "b");
        var (dirStart, dirA, dirB) = (dirs[0], dirs[1], dirs[2]);
        var settings = new InMemorySettingsService();
        var fakeFs = new FakeFileService([dirStart, dirA, dirB]);
        var provider = CreateTestServices(settings, fakeFs);
        App.Services = provider;

        using var ui = new TestUiDispatcherScope();

        var shell = await Dispatcher.UIThread.InvokeAsync<MainShellView>(() => CreateShell(provider, initialPath: dirStart));
        await shell.RestoredFolderTabsTask;

        // 1. Open preset: validator runs off UI thread, does not block UI thread, and mutations run on UI thread.
        var validatorThreads = new ConcurrentBag<int>();
        var tabMutationThreads = new ConcurrentBag<int>();
        var groupMutationThreads = new ConcurrentBag<int>();

        NotifyCollectionChangedEventHandler onTabsChanged = (_, _) => tabMutationThreads.Add(Environment.CurrentManagedThreadId);
        NotifyCollectionChangedEventHandler onGroupsChanged = (_, _) => groupMutationThreads.Add(Environment.CurrentManagedThreadId);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            shell.ViewModelForSession.Tabs.CollectionChanged += onTabsChanged;
            shell.ViewModelForSession.Groups.CollectionChanged += onGroupsChanged;
        });

        var valEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var valRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CanRestorePresetFolderOverrideForTests = path =>
        {
            validatorThreads.Add(Environment.CurrentManagedThreadId);
            valEntered.TrySetResult();
            return valRelease.Task.GetAwaiter().GetResult() && fakeFs.AccessibleDirectories.Contains(path);
        };

        var openPreset = CreatePreset("DispatchedOpen", [dirA, dirB]);
        var openTask = Dispatcher.UIThread.InvokeAsync<bool>(() => shell.OpenGroupPresetAsync(openPreset));
        await valEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Prove the UI thread remains responsive while path validation is awaiting off-thread.
        var uiProbeThread = await Dispatcher.UIThread.InvokeAsync<int>(() => Environment.CurrentManagedThreadId)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ui.UiThreadId, uiProbeThread);

        valRelease.TrySetResult(true);
        Assert.True(await openTask);

        Assert.Contains(validatorThreads, id => id != ui.UiThreadId);
        Assert.NotEmpty(tabMutationThreads);
        Assert.All(tabMutationThreads, id => Assert.Equal(ui.UiThreadId, id));
        Assert.NotEmpty(groupMutationThreads);
        Assert.All(groupMutationThreads, id => Assert.Equal(ui.UiThreadId, id));

        // 2. Save preset (name prompt + replace confirmation) completing from ThreadPool marshals all state writes to UI thread.
        var settingWriteThreads = new ConcurrentBag<int>();
        var confirmPromptThreads = new ConcurrentBag<int>();
        settings.SettingChanged += _ => settingWriteThreads.Add(Environment.CurrentManagedThreadId);

        var group = await Dispatcher.UIThread.InvokeAsync<TabGroupViewModel>(() => Assert.Single(shell.ViewModelForSession.Groups));

        var firstPromptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstPromptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.PresetNamePromptOverrideForTests = (_, _, _) =>
        {
            firstPromptEntered.TrySetResult();
            return firstPromptTcs.Task;
        };
        var saveTask1 = Dispatcher.UIThread.InvokeAsync<TabGroupPreset?>(() => shell.SaveGroupPresetAsync(group));
        await firstPromptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Run(() => firstPromptTcs.TrySetResult("DispatchedSave"));
        var saved1 = await saveTask1;
        Assert.NotNull(saved1);

        var secondPromptEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondPromptTcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaceConfirmTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.PresetNamePromptOverrideForTests = (_, _, _) =>
        {
            secondPromptEntered.TrySetResult();
            return secondPromptTcs.Task;
        };
        shell.ConfirmReplacePresetOverrideForTests = _ =>
        {
            confirmPromptThreads.Add(Environment.CurrentManagedThreadId);
            confirmEntered.TrySetResult();
            return replaceConfirmTcs.Task;
        };

        var saveTask2 = Dispatcher.UIThread.InvokeAsync<TabGroupPreset?>(() => shell.SaveGroupPresetAsync(group));
        await secondPromptEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Run(() => secondPromptTcs.TrySetResult("dispatchedsave"));
        await confirmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Run(() => replaceConfirmTcs.TrySetResult(true));
        var saved2 = await saveTask2;
        Assert.NotNull(saved2);
        Assert.Equal(saved1!.Id, saved2!.Id);

        Assert.NotEmpty(settingWriteThreads);
        Assert.All(settingWriteThreads, id => Assert.Equal(ui.UiThreadId, id));
        // PresetId is an internal auto-property (not observable); verify the actual committed ID
        // on the UI dispatcher. The settings write and the group/tab mutations are observed above.
        Assert.Equal(saved2.Id, await Dispatcher.UIThread.InvokeAsync<Guid?>(() => group.PresetId));
        Assert.NotEmpty(confirmPromptThreads);
        Assert.All(confirmPromptThreads, id => Assert.Equal(ui.UiThreadId, id));

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            shell.ViewModelForSession.Tabs.CollectionChanged -= onTabsChanged;
            shell.ViewModelForSession.Groups.CollectionChanged -= onGroupsChanged;
        });
    }

    [Fact]
    public async Task OpenPreset_PartialRestoreFeedback_PrepareFailure_LoadReadErrors_VsUserCancel()
    {
        var dirs = CreateTempFixtureDirs("partial-load", "start", "a", "b", "c", "other");
        var (dirStart, dirA, dirB, dirC, dirOther) = (dirs[0], dirs[1], dirs[2], dirs[3], dirs[4]);

        // 1. Partial prepare tab creation failure: preserves created group with surviving tabs and reports skipped count.
        ClearToasts();
        var settings1 = new InMemorySettingsService();
        var fakeFs1 = new FakeFileService([dirStart, dirA, dirB, dirC]);
        var createdLists1 = 0;
        var provider1 = CreateTestServices(settings1, fakeFs1, onBeforeCreateFileList: () =>
        {
            var n = Interlocked.Increment(ref createdLists1);
            if (n == 3) // 1 = initial tab, 2 = dirA, 3 = dirB (fails), 4 = dirC
                throw new InvalidOperationException("simulated tab creation failure");
        });
        App.Services = provider1;

        var shell1 = CreateShell(provider1, initialPath: dirStart);
        await shell1.RestoredFolderTabsTask;
        shell1.CanRestorePresetFolderOverrideForTests = p => fakeFs1.AccessibleDirectories.Contains(p);

        var preparePartialPreset = CreatePreset("PreparePartial", [dirA, dirB, dirC]);
        Assert.True(await shell1.OpenGroupPresetAsync(preparePartialPreset));
        var group1 = Assert.Single(shell1.ViewModelForSession.Groups);
        Assert.Equal([dirA, dirC], shell1.ViewModelForSession.Tabs.Skip(1).Select(t => t.FileList.CurrentPath).ToArray());
        Assert.Equal(preparePartialPreset.Id, group1.PresetId);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "info" && t.Message.Contains("1", StringComparison.Ordinal));
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "error");

        // 2. All prepare tab creations fail: reports error and appends nothing.
        ClearToasts();
        var settings2 = new InMemorySettingsService();
        var fakeFs2 = new FakeFileService([dirStart, dirA, dirB]);
        var createdLists2 = 0;
        var provider2 = CreateTestServices(settings2, fakeFs2, onBeforeCreateFileList: () =>
        {
            if (Interlocked.Increment(ref createdLists2) > 1)
                throw new InvalidOperationException("simulated total tab creation failure");
        });
        App.Services = provider2;

        var shell2 = CreateShell(provider2, initialPath: dirStart);
        await shell2.RestoredFolderTabsTask;
        shell2.CanRestorePresetFolderOverrideForTests = p => fakeFs2.AccessibleDirectories.Contains(p);

        var prepareAllFailPreset = CreatePreset("PrepareAllFail", [dirA, dirB]);
        Assert.False(await shell2.OpenGroupPresetAsync(prepareAllFailPreset));
        Assert.Single(shell2.ViewModelForSession.Tabs);
        Assert.Empty(shell2.ViewModelForSession.Groups);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");

        // 3. Partial actual directory load read error: preserves group and reports skipped/unavailable count.
        ClearToasts();
        var settings3 = new InMemorySettingsService();
        var fakeFs3 = new FakeFileService([dirStart, dirA, dirB])
        {
            OnBeforeLoadDirectoryAsync = (path, _) =>
                path == dirB ? Task.FromException(new UnauthorizedAccessException("simulated read denied")) : Task.CompletedTask
        };
        var provider3 = CreateTestServices(settings3, fakeFs3);
        App.Services = provider3;

        var shell3 = CreateShell(provider3, initialPath: dirStart);
        await shell3.RestoredFolderTabsTask;
        shell3.CanRestorePresetFolderOverrideForTests = p => fakeFs3.AccessibleDirectories.Contains(p);

        var partialReadErrPreset = CreatePreset("PartialReadError", [dirA, dirB]);
        Assert.True(await shell3.OpenGroupPresetAsync(partialReadErrPreset));
        var group3 = Assert.Single(shell3.ViewModelForSession.Groups);
        Assert.Equal(partialReadErrPreset.Id, group3.PresetId);
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "info" && t.Message.Contains("1", StringComparison.Ordinal));
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind == "error");

        // 4. All directory loads fail with read error: must NOT report all succeeded (returns false + error toast).
        ClearToasts();
        var settings4 = new InMemorySettingsService();
        var fakeFs4 = new FakeFileService([dirStart, dirA, dirB])
        {
            OnBeforeLoadDirectoryAsync = (path, _) =>
                path == dirA || path == dirB
                    ? Task.FromException(new IOException("simulated volume disconnect"))
                    : Task.CompletedTask
        };
        var provider4 = CreateTestServices(settings4, fakeFs4);
        App.Services = provider4;

        var shell4 = CreateShell(provider4, initialPath: dirStart);
        await shell4.RestoredFolderTabsTask;
        shell4.CanRestorePresetFolderOverrideForTests = p => fakeFs4.AccessibleDirectories.Contains(p);

        var allReadErrPreset = CreatePreset("AllReadError", [dirA, dirB]);
        Assert.False(await shell4.OpenGroupPresetAsync(allReadErrPreset));
        Assert.Contains(ToastManager.Snapshot(), t => t.Kind == "error");
        Assert.DoesNotContain(ToastManager.Snapshot(), t => t.Kind is "info" or "success");

        // 5. User cancels restoring tabs (navigates away / closes tab): must NOT emit false warning or error.
        ClearToasts();
        var settings5 = new InMemorySettingsService();
        var fakeFs5 = new FakeFileService([dirStart, dirA, dirB, dirOther]);
        var dirAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dirBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoads = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakeFs5.OnBeforeLoadDirectoryAsync = async (path, ct) =>
        {
            if (path == dirA)
            {
                dirAEntered.TrySetResult();
                await releaseLoads.Task.WaitAsync(ct);
            }
            else if (path == dirB)
            {
                dirBEntered.TrySetResult();
                await releaseLoads.Task.WaitAsync(ct);
            }
        };

        var provider5 = CreateTestServices(settings5, fakeFs5);
        App.Services = provider5;

        var shell5 = CreateShell(provider5, initialPath: dirStart);
        await shell5.RestoredFolderTabsTask;
        shell5.CanRestorePresetFolderOverrideForTests = p => fakeFs5.AccessibleDirectories.Contains(p);

        var userCancelPreset = CreatePreset("UserCanceled", [dirA, dirB]);
        var openTask5 = shell5.OpenGroupPresetAsync(userCancelPreset);
        await Task.WhenAll(
            dirAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)),
            dirBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5)));

        var tabA = shell5.ViewModelForSession.Tabs.Single(t => t.FileList.CurrentPath == dirA);
        var tabB = shell5.ViewModelForSession.Tabs.Single(t => t.FileList.CurrentPath == dirB);

        // User navigates tabA away and closes tabB while both are still loading.
        await tabA.FileList.NavigateToAsync(dirOther);
        shell5.ViewModelForSession.RemoveTab(tabB);
        tabB.FileList.StopDirectoryWork();

        releaseLoads.TrySetResult();
        Assert.True(await openTask5);
        Assert.Empty(ToastManager.Snapshot());
    }

    private string[] CreateTempFixtureDirs(string prefix, params string[] names)
    {
        var root = Directory.CreateTempSubdirectory($"fkfinder-workgroup-{prefix}-").FullName;
        _temporaryFixtureRoots.Add(root);
        return names.Select(name => Directory.CreateDirectory(Path.Combine(root, name)).FullName).ToArray();
    }

    private static string FakeDir(string name)
        => Path.Combine(Path.GetPathRoot(Path.GetTempPath()) ?? "/", "fkfinder-workgroup-fake", name);

    private static TabGroupPreset CreatePreset(string name, string[] paths, int selectedIndex = 0)
    {
        var indices = Enumerable.Range(0, paths.Length).ToArray();
        var safeSelected = Math.Clamp(selectedIndex, 0, Math.Max(0, paths.Length - 1));
        var group = new FolderTabGroupSession(
            Guid.NewGuid(),
            name,
            ColorIndex: 0,
            IsCollapsed: false,
            TabIndices: indices,
            Layout: PaneLayout.Single,
            PaneIndices: [safeSelected],
            SelectedIndex: safeSelected,
            ActivePaneSlotIndex: 0);
        return TabGroupPreset.Capture(name, paths, group)
            ?? throw new InvalidOperationException($"Failed to create preset '{name}'.");
    }

    private static Task<bool> RunShellOpenAndTrack(MainShellView shell, TabGroupPreset preset)
    {
        var method = typeof(MainShellView).GetMethod("RunOpenGroupPreset", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("RunOpenGroupPreset not found.");
        method.Invoke(shell, [preset]);
        return shell.LastOpenGroupPresetTaskForTests ?? Task.FromResult(false);
    }

    private static void ClearToasts()
    {
        foreach (var item in ToastManager.Snapshot())
            ToastManager.Dismiss(item.Id);
    }

    private static PointerEvent CreatePointerEvent()
        => (PointerEvent)RuntimeHelpers.GetUninitializedObject(typeof(PointerEvent));

    private static T? FindFirstComponent<T>(Node? root) where T : class
    {
        if (root == null) return null;
        if (root is T match) return match;
        if (root is AwBackdropGlassSurface glass)
            return FindFirstComponent<T>(glass.Child);
        if (root is ElementNode el)
        {
            foreach (var child in el.Children)
            {
                var found = FindFirstComponent<T>(child);
                if (found != null) return found;
            }
            return null;
        }
        if (root is global::AwAUI.UI.Component comp)
        {
            var wrapped = GetWrappedChildNode(comp);
            if (wrapped != null)
                return FindFirstComponent<T>(wrapped);
        }
        return null;
    }

    private static ElementNode? FindByAttribute(Node? root, string attrName, string attrValue)
    {
        if (root == null) return null;
        if (root is AwBackdropGlassSurface glass)
            return FindByAttribute(glass.Child, attrName, attrValue);
        if (root is ElementNode el)
        {
            if (string.Equals(el.Attributes[attrName], attrValue, StringComparison.Ordinal))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindByAttribute(child, attrName, attrValue);
                if (found != null) return found;
            }
            return null;
        }
        if (root is global::AwAUI.UI.Component comp)
        {
            var wrapped = GetWrappedChildNode(comp);
            if (wrapped != null)
                return FindByAttribute(wrapped, attrName, attrValue);
        }
        return null;
    }

    private static Node? GetWrappedChildNode(global::AwAUI.UI.Component comp)
    {
        var type = comp.GetType();
        var prop = type.GetProperty("Child", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? type.GetProperty("Content", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.GetValue(comp) is Node node)
            return node;
        var buildMethod = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic);
        return buildMethod?.Invoke(comp, null) as Node;
    }

    private static void SetSingleSidebarOpen(MainShellView shell, bool open)
    {
        var method = typeof(MainShellView).GetMethod("SetRailMode", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        method!.Invoke(shell, [!open]);
    }

    private ServiceProvider CreateTestServices(ISettingsService settings, FakeFileService fakeFs, Action? onBeforeCreateFileList = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton<IFileService>(fakeFs);
        services.AddSingleton<IDirectoryPreferencesService>(new InMemoryDirectoryPreferencesService());
        services.AddTransient<FileListColumnLayoutService>();
        services.AddScoped<NavigationViewModel>();
        services.AddScoped<FileOpsViewModel>();
        services.AddScoped<SearchViewModel>();
        services.AddScoped<ArchiveViewModel>();
        services.AddScoped<AiViewModel>();
        services.AddScoped<PinnedFoldersViewModel>();
        services.AddScoped<SortFilterViewModel>();
        services.AddScoped<FileListViewModel>(sp =>
        {
            onBeforeCreateFileList?.Invoke();
            var vm = new FileListViewModel(
                sp.GetRequiredService<NavigationViewModel>(),
                sp.GetRequiredService<FileOpsViewModel>(),
                sp.GetRequiredService<SearchViewModel>(),
                sp.GetRequiredService<ArchiveViewModel>(),
                sp.GetRequiredService<AiViewModel>(),
                sp.GetRequiredService<PinnedFoldersViewModel>(),
                sp.GetRequiredService<SortFilterViewModel>(),
                sp.GetRequiredService<IFileService>(),
                settingsService: sp.GetRequiredService<ISettingsService>());
            vm.UseColumnLayoutService(sp.GetRequiredService<FileListColumnLayoutService>());
            vm.UseDirectoryPreferences(sp.GetRequiredService<IDirectoryPreferencesService>());
            return vm;
        });
        services.AddScoped<MainWindowViewModel>();
        var provider = services.BuildServiceProvider();
        _providersToClean.Add(provider);
        return provider;
    }

    private MainShellView CreateShell(ServiceProvider provider, string? initialPath)
    {
        var scope = provider.CreateScope();
        _scopesToClean.Add(scope);
        var vm = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var shell = new MainShellView(
            vm,
            provider,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: initialPath,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);
        _shellsToClean.Add(shell);
        return shell;
    }

    private ExplorerTabViewModel AddFolderTab(ServiceProvider provider, MainShellView shell)
    {
        var scope = provider.CreateScope();
        _scopesToClean.Add(scope);
        var list = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
        return shell.ViewModelForSession.AddTab(list, select: false, inheritGroup: false);
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? SettingChanged;

        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            try
            {
                var target = typeof(T);
                if (target.IsEnum) return (T)Enum.Parse(target, raw, ignoreCase: true);
                if (target == typeof(bool)) return (T)(object)bool.Parse(raw);
                if (target == typeof(int)) return (T)(object)int.Parse(raw);
                if (target == typeof(double)) return (T)(object)double.Parse(raw);
                return (T)(object)raw;
            }
            catch
            {
                return defaultValue;
            }
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InMemoryDirectoryPreferencesService : IDirectoryPreferencesService
    {
        private readonly Dictionary<string, DirectoryPreferences> _prefs = new(StringComparer.Ordinal);

        public Task<DirectoryPreferences?> ReadAsync(string path)
        {
            var key = DirectoryPreferencesPath.Normalize(path);
            return Task.FromResult(_prefs.TryGetValue(key, out var value) ? value : null);
        }

        public Task SaveAsync(string path, DirectoryPreferences preferences)
        {
            _prefs[DirectoryPreferencesPath.Normalize(path)] = preferences;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string path)
        {
            _prefs.Remove(DirectoryPreferencesPath.Normalize(path));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeFileService : IFileService
    {
        public HashSet<string> AccessibleDirectories { get; }
        public Func<string, CancellationToken, Task>? OnBeforeLoadDirectoryAsync { get; set; }

        public FakeFileService(IEnumerable<string> accessibleDirectories)
        {
            AccessibleDirectories = new HashSet<string>(accessibleDirectories, StringComparer.Ordinal);
            HomeDirectory = AccessibleDirectories.FirstOrDefault() ?? FakeDir("home");
            RootDirectory = Path.GetPathRoot(HomeDirectory) ?? "/";
            TrashDirectory = Path.Combine(HomeDirectory, ".Trash");
        }

        public string HomeDirectory { get; }
        public string RootDirectory { get; }
        public string TrashDirectory { get; }

        public async Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
        {
            if (OnBeforeLoadDirectoryAsync is { } hook)
                await hook(path, cancellationToken).ConfigureAwait(false);

            if (!AccessibleDirectories.Contains(path))
                return [];

            var samplePath = Path.Combine(path, "item.txt");
            return
            [
                new FileSystemEntry
                {
                    FullPath = samplePath,
                    Name = "item.txt",
                    IsDirectory = false,
                    Extension = ".txt",
                    IsReadable = true,
                    IsWritable = true
                }
            ];
        }

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var items = await GetDirectoryContentsAsync(path, cancellationToken).ConfigureAwait(false);
            yield return items;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            if (!AccessibleDirectories.Contains(path))
                return Task.FromResult<FileSystemEntry?>(null);

            return Task.FromResult<FileSystemEntry?>(new FileSystemEntry
            {
                FullPath = path,
                Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                IsDirectory = true,
                Extension = string.Empty,
                IsReadable = true,
                IsWritable = true
            });
        }

        public Task<bool> ExistsAsync(string path) => Task.FromResult(AccessibleDirectories.Contains(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? path;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => throw new NotSupportedException();
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    public class TestAwDispatcherProxy : DispatchProxy
    {
        private int _threadId;
        private Action<Action>? _post;

        internal void Configure(int threadId, Action<Action> post)
        {
            _threadId = threadId;
            _post = post;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null)
                return null;

            if (targetMethod.Name == "CheckAccess")
                return Environment.CurrentManagedThreadId == _threadId;

            if (targetMethod.Name == "Post" && args is { Length: >= 1 } && args[0] is Action action)
            {
                _post?.Invoke(action);
                return null;
            }

            if (targetMethod.Name == "VerifyAccess")
            {
                if (Environment.CurrentManagedThreadId != _threadId)
                    throw new InvalidOperationException("Call from invalid thread.");
                return null;
            }

            return targetMethod.ReturnType != typeof(void) && targetMethod.ReturnType.IsValueType
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private sealed class TestUiDispatcherScope : IDisposable
    {
        private static readonly FieldInfo AwDispatcherField = typeof(Dispatcher)
            .GetField("_awDispatcher", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_awDispatcher field not found.");
        private static readonly FieldInfo UiThreadIdField = typeof(Dispatcher)
            .GetField("_uiThreadId", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_uiThreadId field not found.");

        private readonly object? _savedAwDispatcher;
        private readonly int _savedUiThreadId;
        private readonly BlockingCollection<Action> _queue = new();
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new();
        private int _uiThreadId;
        private bool _disposed;

        public int UiThreadId => _uiThreadId;

        public TestUiDispatcherScope()
        {
            _savedAwDispatcher = AwDispatcherField.GetValue(null);
            _savedUiThreadId = (int)(UiThreadIdField.GetValue(null) ?? 0);

            _thread = new Thread(RunLoop)
            {
                IsBackground = true,
                Name = "WorkgroupPresetTestUI"
            };
            _thread.Start();
            if (!_ready.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Test UI dispatcher thread did not start.");
        }

        private void RunLoop()
        {
            _uiThreadId = Environment.CurrentManagedThreadId;
            var proxy = DispatchProxy.Create<global::AwAUI.Threading.IDispatcher, TestAwDispatcherProxy>();
            ((TestAwDispatcherProxy)(object)proxy).Configure(_uiThreadId, action =>
            {
                try { _queue.Add(action); }
                catch (InvalidOperationException) { }
            });
            Dispatcher.Attach(proxy);
            _ready.Set();

            foreach (var work in _queue.GetConsumingEnumerable())
            {
                try { work(); }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            AwDispatcherField.SetValue(null, _savedAwDispatcher);
            UiThreadIdField.SetValue(null, _savedUiThreadId);
            _queue.CompleteAdding();
            _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
            _ready.Dispose();
        }
    }
}
