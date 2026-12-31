using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Runtime state for a tab group inside an AwAUI window.
/// </summary>
internal sealed class TabGroupState
{
    public string Id { get; }
    public string Name { get; set; }
    public string ColorHex { get; set; }
    public bool IsCollapsed { get; set; }
    public string? PresetId { get; set; }
    public List<string> MemberTabIds { get; }

    public TabGroupState(
        string id,
        string name,
        string colorHex,
        bool isCollapsed = false,
        string? presetId = null,
        IEnumerable<string>? memberTabIds = null)
    {
        Id = id;
        Name = name;
        ColorHex = colorHex;
        IsCollapsed = isCollapsed;
        PresetId = presetId;
        MemberTabIds = memberTabIds != null
            ? new List<string>(memberTabIds)
            : new List<string>();
    }

    public TabGroupInfo ToGroupInfo() => new(Id, Name, ColorHex, IsCollapsed);
}

/// <summary>
/// Coordinates AwAUI tab groups, full <see cref="TabGroupPreset"/> save/restore (including
/// per-tab <see cref="FolderTabViewState"/>), and folder session persistence.
/// </summary>
internal sealed class TabGroupCoordinator
{
    /// <summary>Exact Avalonia TabGroupViewModel palette.</summary>
    public static readonly string[] Palette =
    [
        "#286BF5", "#D90083", "#287B59", "#884DB3",
        "#AF512C", "#7B652C", "#36747F", "#5E5DB9"
    ];

    private readonly List<TabGroupState> _groups = [];

    public event Action? Changed;

    public IReadOnlyList<TabGroupState> Groups => _groups;

    public IReadOnlyList<TabGroupInfo> ToGroupInfos()
    {
        if (_groups.Count == 0) return [];
        var result = new TabGroupInfo[_groups.Count];
        for (var i = 0; i < _groups.Count; i++)
            result[i] = _groups[i].ToGroupInfo();
        return result;
    }

    public TabGroupState? GetGroup(string groupId)
    {
        if (string.IsNullOrEmpty(groupId)) return null;
        for (var i = 0; i < _groups.Count; i++)
        {
            if (string.Equals(_groups[i].Id, groupId, StringComparison.Ordinal))
                return _groups[i];
        }
        return null;
    }

    public TabGroupState? GetGroupForTab(string tabId)
    {
        if (string.IsNullOrEmpty(tabId)) return null;
        for (var i = 0; i < _groups.Count; i++)
        {
            if (_groups[i].MemberTabIds.Contains(tabId))
                return _groups[i];
        }
        return null;
    }

    public TabGroupState? FindGroupByPresetId(string presetId)
    {
        if (string.IsNullOrWhiteSpace(presetId)) return null;
        for (var i = 0; i < _groups.Count; i++)
        {
            if (string.Equals(_groups[i].PresetId, presetId, StringComparison.OrdinalIgnoreCase))
                return _groups[i];
        }
        return null;
    }

    public TabGroupState CreateGroup(
        string name,
        IEnumerable<string> tabIds,
        string? colorHex = null,
        string? presetId = null)
    {
        var members = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var adjacentColors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (tabIds != null)
        {
            foreach (var rawId in tabIds)
            {
                if (string.IsNullOrWhiteSpace(rawId) || !seen.Add(rawId))
                    continue;
                var ownerIdx = FindGroupIndexForTab(rawId);
                if (ownerIdx >= 0)
                {
                    adjacentColors.Add(_groups[ownerIdx].ColorHex);
                    if (ownerIdx > 0) adjacentColors.Add(_groups[ownerIdx - 1].ColorHex);
                    if (ownerIdx + 1 < _groups.Count) adjacentColors.Add(_groups[ownerIdx + 1].ColorHex);
                }
                DetachTabInternal(rawId);
                members.Add(rawId);
            }
        }
        if (_groups.Count > 0)
            adjacentColors.Add(_groups[^1].ColorHex);

        var resolvedColor = !string.IsNullOrWhiteSpace(colorHex)
            ? colorHex.Trim()
            : PickNextPaletteColor(adjacentColors);
        var resolvedName = string.IsNullOrWhiteSpace(name) ? "分组" : name.Trim();
        var resolvedPresetId = string.IsNullOrWhiteSpace(presetId) ? null : presetId.Trim();

        var group = new TabGroupState(
            id: Guid.NewGuid().ToString("N"),
            name: resolvedName,
            colorHex: resolvedColor,
            isCollapsed: false,
            presetId: resolvedPresetId,
            memberTabIds: members);

        _groups.Add(group);
        Changed?.Invoke();
        return group;
    }

    public bool RenameGroup(string groupId, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) return false;
        var group = GetGroup(groupId);
        if (group == null) return false;
        var trimmed = newName.Trim();
        if (string.Equals(group.Name, trimmed, StringComparison.Ordinal))
            return true;
        group.Name = trimmed;
        Changed?.Invoke();
        return true;
    }

    public bool RecolorGroup(string groupId, string colorHex)
    {
        if (string.IsNullOrWhiteSpace(colorHex)) return false;
        var group = GetGroup(groupId);
        if (group == null) return false;
        var trimmed = colorHex.Trim();
        if (string.Equals(group.ColorHex, trimmed, StringComparison.OrdinalIgnoreCase))
            return true;
        group.ColorHex = trimmed;
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// Toggles the collapsed state of the specified group and returns the new <see cref="TabGroupState.IsCollapsed"/> value.
    /// </summary>
    public bool ToggleCollapse(string groupId)
    {
        var group = GetGroup(groupId);
        if (group == null) return false;
        group.IsCollapsed = !group.IsCollapsed;
        Changed?.Invoke();
        return group.IsCollapsed;
    }

    public bool AddTabToGroup(string tabId, string groupId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        var target = GetGroup(groupId);
        if (target == null) return false;
        if (target.MemberTabIds.Contains(tabId))
            return true;

        DetachTabInternal(tabId);
        // Re-check in case target was not removed (target cannot be emptied by detaching a non-member).
        target.MemberTabIds.Add(tabId);
        Changed?.Invoke();
        return true;
    }

    public bool RemoveTabFromGroup(string tabId)
    {
        if (string.IsNullOrWhiteSpace(tabId)) return false;
        if (!DetachTabInternal(tabId))
            return false;
        Changed?.Invoke();
        return true;
    }

    public bool Ungroup(string groupId)
    {
        var group = GetGroup(groupId);
        if (group == null) return false;
        _groups.Remove(group);
        Changed?.Invoke();
        return true;
    }

    public IReadOnlyList<string> GetMemberTabIds(string groupId)
    {
        var group = GetGroup(groupId);
        return group == null ? [] : group.MemberTabIds.ToArray();
    }

    /// <summary>
    /// Captures all valid tab paths and their per-tab <see cref="FolderTabViewState"/> into a
    /// persistent <see cref="TabGroupPreset"/> via <see cref="TabGroupPresets.Save"/>.
    /// </summary>
    public TabGroupPreset? SavePreset(
        ISettingsService settings,
        string name,
        IReadOnlyList<(string Path, FolderTabViewState? ViewState)> tabs,
        string? existingPresetId = null)
    {
        if (settings == null || string.IsNullOrWhiteSpace(name) || tabs == null || tabs.Count == 0)
            return null;

        var trimmedName = name.Trim();
        var paths = new string?[tabs.Count];
        var indices = new List<int>(tabs.Count);
        var viewStates = new Dictionary<int, FolderTabViewState>();
        var preferences = new Dictionary<int, DirectoryPreferences>();

        for (var i = 0; i < tabs.Count; i++)
        {
            var (path, viewState) = tabs[i];
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.Contains('\0'))
                continue;

            paths[i] = path;
            indices.Add(i);

            if (viewState?.Preferences != null)
            {
                viewStates[i] = viewState;
                preferences[i] = viewState.Preferences;
            }
        }

        if (indices.Count == 0)
            return null;

        Guid? presetGuid = Guid.TryParse(existingPresetId, out var parsed) ? parsed : null;
        var existingGroup = presetGuid.HasValue ? FindGroupByPresetId(presetGuid.Value.ToString("D")) : null;
        var existingPresets = TabGroupPresets.Read(settings);
        var colorIndex = existingGroup != null
            ? ResolvePaletteIndex(existingGroup.ColorHex)
            : existingPresets.Length % Palette.Length;
        colorIndex = Math.Clamp(colorIndex, 0, TabGroupViewModel.ColorCount - 1);

        var groupSession = new FolderTabGroupSession(
            Id: Guid.NewGuid(),
            Name: trimmedName,
            ColorIndex: colorIndex,
            IsCollapsed: false,
            TabIndices: indices.ToArray(),
            Layout: PaneLayout.Single,
            PaneIndices: [indices[0]],
            SelectedIndex: indices[0],
            ActivePaneSlotIndex: 0)
        {
            PresetId = presetGuid
        };

        var preset = TabGroupPreset.Capture(
            trimmedName,
            paths,
            groupSession,
            id: presetGuid,
            preferences: preferences.Count > 0 ? preferences : null,
            viewStates: viewStates.Count > 0 ? viewStates : null);
        if (preset == null)
            return null;

        TabGroupPresets.Save(settings, preset);
        return preset;
    }

    /// <summary>
    /// Restores a <see cref="TabGroupPreset"/>. If a group linked to <paramref name="preset"/> is
    /// already open, expands and activates it without creating duplicate tabs. Otherwise opens all
    /// tabs in <see cref="TabGroupPreset.Session"/> with their per-tab <see cref="FolderTabViewState"/>
    /// (without overwriting global defaults), groups them under <see cref="TabGroupPreset.Name"/>,
    /// and links <see cref="TabGroupState.PresetId"/>.
    /// </summary>
    public TabGroupState? ApplyPreset(
        TabGroupPreset preset,
        IReadOnlyList<string> openGroupIds,
        Func<string, FolderTabViewState?, string> openTabWithState,
        Action<string> activateGroup)
    {
        if (preset?.Session?.Paths == null || openTabWithState == null || activateGroup == null)
            return null;

        var presetIdStr = preset.Id.ToString("D");
        var openSet = new HashSet<string>(openGroupIds ?? [], StringComparer.Ordinal);

        TabGroupState? existing = null;
        for (var i = 0; i < _groups.Count; i++)
        {
            var g = _groups[i];
            if (!openSet.Contains(g.Id)) continue;
            if (string.Equals(g.PresetId, presetIdStr, StringComparison.OrdinalIgnoreCase))
            {
                existing = g;
                break;
            }
        }
        if (existing == null)
        {
            for (var i = 0; i < _groups.Count; i++)
            {
                var g = _groups[i];
                if (!openSet.Contains(g.Id)) continue;
                if (!string.IsNullOrEmpty(g.PresetId) &&
                    string.Equals(g.Name, preset.Name, StringComparison.OrdinalIgnoreCase))
                {
                    existing = g;
                    break;
                }
            }
        }

        if (existing != null)
        {
            if (existing.IsCollapsed)
            {
                existing.IsCollapsed = false;
                Changed?.Invoke();
            }
            activateGroup(existing.Id);
            return existing;
        }

        var session = preset.Session;
        var paths = session.Paths;
        if (paths.Length == 0)
            return null;

        IEnumerable<int> orderedIndices = session.Groups is { Length: 1 } groups &&
                                          groups[0]?.TabIndices is { Length: > 0 } memberIndices
            ? memberIndices.Where(idx => idx >= 0 && idx < paths.Length)
            : Enumerable.Range(0, paths.Length);

        var openedTabIds = new List<string>();
        foreach (var idx in orderedIndices)
        {
            var path = paths[idx];
            if (string.IsNullOrWhiteSpace(path))
                continue;

            FolderTabViewState? viewState = null;
            if (session.ViewStates != null && session.ViewStates.TryGetValue(idx, out var foundState))
                viewState = foundState;

            var tabId = openTabWithState(path, viewState);
            if (!string.IsNullOrWhiteSpace(tabId))
                openedTabIds.Add(tabId);
        }

        if (openedTabIds.Count == 0)
            return null;

        var colorHex = session.Groups is { Length: > 0 } gs && gs[0] != null
            ? Palette[Math.Abs(gs[0].ColorIndex) % Palette.Length]
            : PickNextPaletteColor();

        var created = CreateGroup(preset.Name, openedTabIds, colorHex, presetId: presetIdStr);
        activateGroup(created.Id);
        return created;
    }

    internal static bool IsSessionRestoreEnabled(ISettingsService? settings)
        => settings?.Get(FolderTabSession.EnabledKey, false) == true;

    internal static bool CanRestoreFolder(string path)
        => (!DistributionChannel.IsAppStore || DirectoryAccess.Current.CanAccess(path)) && Directory.Exists(path);

    internal static FolderTabSession CaptureTabSession(MainWindowViewModel? vm, bool? sidebarOpen = null)
    {
        if (vm == null)
            return new FolderTabSession([], 0);

        var selectedIndex = vm.SelectedTab != null ? vm.Tabs.IndexOf(vm.SelectedTab) : 0;
        if (selectedIndex < 0)
            selectedIndex = 0;

        return FolderTabSession.Capture(
            vm.Tabs.Select(tab =>
                tab.FileList.IsSearchMode || tab.FileList.IsArchiveView ? null : tab.FileList.CurrentPath),
            selectedIndex,
            vm.CaptureGroups(),
            viewStates: vm.Tabs.Select((tab, i) => (tab, i)).ToDictionary(p => p.i, p => p.tab.FileList.CaptureTabViewState()),
            sidebarOpen: sidebarOpen,
            splitSidebarOpen: vm.Tabs.Select((tab, i) => (tab, i)).ToDictionary(p => p.i, p => p.tab.IsSplitSidebarOpen));
    }

    internal static FolderWindowSession CaptureWindowSession(IEnumerable<FolderTabSession> windows, int selectedWindowIndex)
        => FolderWindowSession.Capture(windows, selectedWindowIndex);

    internal static void SaveWindowSession(ISettingsService? settings, FolderWindowSession? session)
    {
        if (settings == null || session == null)
            return;
        session.Save(settings);
    }

    internal static void SaveWindowSession(ISettingsService? settings, IEnumerable<FolderTabSession> windows, int selectedWindowIndex)
    {
        if (settings == null || windows == null)
            return;
        FolderWindowSession.Capture(windows, selectedWindowIndex).Save(settings);
    }

    internal static FolderWindowSession? RestoreWindowSession(ISettingsService? settings, Func<string, bool>? canRestore = null)
    {
        if (settings == null)
            return null;
        return FolderWindowSession.Read(settings, canRestore ?? CanRestoreFolder);
    }

    internal static FolderTabSession? RestoreTabSession(ISettingsService? settings, Func<string, bool>? canRestore = null)
    {
        var windowSession = RestoreWindowSession(settings, canRestore);
        if (windowSession == null || windowSession.Windows.Length == 0)
            return null;
        var windowIndex = Math.Clamp(windowSession.SelectedWindowIndex, 0, windowSession.Windows.Length - 1);
        var session = windowSession.Windows[windowIndex];
        return session.Paths.Length == 0 ? null : session;
    }

    internal void SaveSession(ISettingsService settings, FolderWindowSession session)
        => SaveWindowSession(settings, session);

    internal void SaveSession(ISettingsService settings, FolderTabSession session)
    {
        if (settings == null || session == null)
            return;
        SaveWindowSession(settings, [session], 0);
    }

    public void SaveSession(ISettingsService settings, IReadOnlyList<string> tabPaths, int activeIndex)
    {
        if (settings == null || tabPaths == null)
            return;
        var clampedIndex = tabPaths.Count == 0 ? 0 : Math.Clamp(activeIndex, 0, tabPaths.Count - 1);
        var session = FolderTabSession.Capture(tabPaths, clampedIndex);
        session.Save(settings);
    }

    public (IReadOnlyList<string> Paths, int ActiveIndex)? RestoreSession(ISettingsService settings)
    {
        var session = RestoreTabSession(settings);
        if (session == null || session.Paths.Length == 0)
            return null;

        var activeIndex = Math.Clamp(session.SelectedIndex, 0, session.Paths.Length - 1);
        return (session.Paths, activeIndex);
    }

    private bool DetachTabInternal(string tabId)
    {
        var removed = false;
        for (var i = _groups.Count - 1; i >= 0; i--)
        {
            var group = _groups[i];
            if (group.MemberTabIds.Remove(tabId))
            {
                removed = true;
                if (group.MemberTabIds.Count == 0)
                    _groups.RemoveAt(i);
            }
        }
        return removed;
    }

    private int FindGroupIndexForTab(string tabId)
    {
        for (var i = 0; i < _groups.Count; i++)
        {
            if (_groups[i].MemberTabIds.Contains(tabId))
                return i;
        }
        return -1;
    }

    private string PickNextPaletteColor(HashSet<string>? adjacentColors = null)
    {
        var avoid = adjacentColors;
        if (avoid == null && _groups.Count > 0)
        {
            avoid = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { _groups[^1].ColorHex };
        }

        var bestIndex = 0;
        var bestIsAdjacent = true;
        var bestCount = int.MaxValue;
        for (var i = 0; i < Palette.Length; i++)
        {
            var candidate = Palette[i];
            var isAdjacent = avoid != null && avoid.Contains(candidate);
            var count = 0;
            for (var j = 0; j < _groups.Count; j++)
            {
                if (string.Equals(_groups[j].ColorHex, candidate, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
            if ((bestIsAdjacent && !isAdjacent) || (bestIsAdjacent == isAdjacent && count < bestCount))
            {
                bestIsAdjacent = isAdjacent;
                bestCount = count;
                bestIndex = i;
            }
        }
        return Palette[bestIndex];
    }

    private static int ResolvePaletteIndex(string colorHex)
    {
        for (var i = 0; i < Palette.Length; i++)
        {
            if (string.Equals(Palette[i], colorHex, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return 0;
    }
}
