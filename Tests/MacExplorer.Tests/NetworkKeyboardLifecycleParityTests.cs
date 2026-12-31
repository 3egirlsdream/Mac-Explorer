using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class NetworkKeyboardLifecycleParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");
    private static readonly MethodInfo ComponentOnMountMethod =
        typeof(Component).GetMethod("OnMount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnMount() not found.");
    private static readonly MethodInfo ComponentOnUnmountMethod =
        typeof(Component).GetMethod("OnUnmount", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.OnUnmount() not found.");
    private static readonly PropertyInfo ComponentIsMountedProp =
        typeof(Component).GetProperty("IsMounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.IsMounted not found.");

    public NetworkKeyboardLifecycleParityTests()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    private sealed class InMemoryVolumeMonitor : IVolumeMonitorService
    {
        public List<VolumeInfo> MutableVolumes { get; } = [];
        public IReadOnlyList<VolumeInfo> ExternalVolumes => MutableVolumes.ToArray();
        public event Action? VolumesChanged;
        public void Notify() => VolumesChanged?.Invoke();
        public bool IsExternalVolume(string path) => MutableVolumes.Any(v => path.StartsWith(v.Path, StringComparison.Ordinal));

        public Task<bool> EjectVolumeAsync(string path)
        {
            var removed = MutableVolumes.RemoveAll(v => string.Equals(v.Path, path, StringComparison.Ordinal)) > 0;
            if (removed) Notify();
            return Task.FromResult(removed);
        }

        public void Dispose() { }
    }

    private static VolumeInfo MakeNetworkVolume(string name, string path, string sourceUrl, string mountId) => new()
    {
        DisplayName = name,
        Path = path,
        IsNetwork = true,
        SourceUrl = sourceUrl,
        MountId = mountId
    };

    private static (NetworkView View, InMemoryVolumeMonitor Volumes, List<string> Navigated) CreateHarness(params VolumeInfo[] initialVolumes)
    {
        var volumes = new InMemoryVolumeMonitor();
        volumes.MutableVolumes.AddRange(initialVolumes);
        var services = new ServiceCollection()
            .AddSingleton<IVolumeMonitorService>(volumes)
            .BuildServiceProvider();
        var navigated = new List<string>();
        var view = new NetworkView(services, p => navigated.Add(p));
        MountComponent(view);
        return (view, volumes, navigated);
    }

    [Fact]
    public void BuildRoot_BindsTabIndexZeroAndStableRef_AndRowSelectionSupportsClickAndRightClick()
    {
        var alpha = MakeNetworkVolume("Alpha Share", "/Volumes/Alpha", "smb://nas.local/Alpha", "smb:alpha");
        var beta = MakeNetworkVolume("Beta Share", "/Volumes/Beta", "smb://nas.local/Beta", "smb:beta");
        var (view, _, navigated) = CreateHarness(alpha, beta);
        try
        {
            var root1 = Assert.IsType<Div>(BuildNode(view));
            Assert.True(root1.TabIndex == 0);
            Assert.NotNull(root1.Ref);

            var rows = view.LocationsForTest;
            Assert.Equal(2, rows.Count);
            var alphaId = rows.Single(r => r.Name == "Alpha Share").Identity;
            var betaId = rows.Single(r => r.Name == "Beta Share").Identity;

            var rowElements = FindRowElements(root1);
            Assert.Equal(2, rowElements.Count);
            Assert.All(rowElements, el => Assert.False(HasClass(el, "selected")));

            // Left-click selects row and clears more-menu without throwing when headless Ref.Current is null
            rowElements[0].OnClick?.Invoke(CreatePointerEvent("click", clickCount: 1));
            Assert.Equal(alphaId, view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);

            var root2 = Assert.IsType<Div>(BuildNode(view));
            Assert.Same(root1.Ref, root2.Ref);
            var rowsAfterClick = FindRowElements(root2);
            Assert.True(HasClass(rowsAfterClick[0], "selected"));
            Assert.False(HasClass(rowsAfterClick[1], "selected"));
            Assert.Empty(FindPopoverElements(root2));

            // Right-click selects target row and opens its more-menu popover
            rowsAfterClick[1].OnPointerDown?.Invoke(CreatePointerEvent("pointerdown", button: PointerButtons.Right));
            Assert.Equal(betaId, view.SelectedIdentityForTest);
            Assert.Equal(betaId, view.MoreMenuIdentityForTest);

            var root3 = Assert.IsType<Div>(BuildNode(view));
            var rowsAfterRightClick = FindRowElements(root3);
            Assert.False(HasClass(rowsAfterRightClick[0], "selected"));
            Assert.True(HasClass(rowsAfterRightClick[1], "selected"));
            Assert.Single(FindPopoverElements(root3));

            // Double-click selects and navigates to the volume path
            rowsAfterRightClick[0].OnClick?.Invoke(CreatePointerEvent("click", clickCount: 2));
            DrainPendingUiJobs();
            Assert.Equal(alphaId, view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);
            Assert.Contains("/Volumes/Alpha", navigated);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    [Fact]
    public void KeyboardNavigation_ArrowHomeEndShiftF10EscapeAndEnter_WorksWithRealKeyEvents()
    {
        var alpha = MakeNetworkVolume("Alpha Share", "/Volumes/Alpha", "smb://nas.local/Alpha", "smb:alpha");
        var beta = MakeNetworkVolume("Beta Share", "/Volumes/Beta", "smb://nas.local/Beta", "smb:beta");
        var gamma = MakeNetworkVolume("Gamma Share", "/Volumes/Gamma", "smb://nas.local/Gamma", "smb:gamma");
        var (view, _, navigated) = CreateHarness(alpha, beta, gamma);
        try
        {
            var rows = view.LocationsForTest;
            Assert.Equal(3, rows.Count);
            var id0 = rows[0].Identity;
            var id1 = rows[1].Identity;
            var id2 = rows[2].Identity;

            // ArrowDown from unselected picks row 0
            var root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            Assert.Equal(id0, view.SelectedIdentityForTest);

            // ArrowDown moves to row 1 and updates "selected" class
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.True(HasClass(FindRowElements(root)[0], "selected"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            Assert.Equal(id1, view.SelectedIdentityForTest);

            // End jumps to last row; another ArrowDown clamps at last row
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.True(HasClass(FindRowElements(root)[1], "selected"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            Assert.Equal(id2, view.SelectedIdentityForTest);

            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            Assert.Equal(id2, view.SelectedIdentityForTest);

            // ArrowUp moves back to row 1
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowUp"));
            Assert.Equal(id1, view.SelectedIdentityForTest);

            // Shift+F10 opens more-menu popover for selected row
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("F10", KeyModifiers.Shift));
            Assert.Equal(id1, view.MoreMenuIdentityForTest);

            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Single(FindPopoverElements(root));

            // Escape closes popover while keeping selected row intact
            root.OnKeyDown?.Invoke(CreateKeyEvent("Escape"));
            Assert.Null(view.MoreMenuIdentityForTest);
            Assert.Equal(id1, view.SelectedIdentityForTest);

            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Empty(FindPopoverElements(root));
            Assert.True(HasClass(FindRowElements(root)[1], "selected"));

            // Shift+F10 then Home jumps to row 0 and clears popover
            root.OnKeyDown?.Invoke(CreateKeyEvent("F10", KeyModifiers.Shift));
            Assert.Equal(id1, view.MoreMenuIdentityForTest);

            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Home"));
            Assert.Equal(id0, view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);

            // ArrowUp at row 0 clamps at row 0
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowUp"));
            Assert.Equal(id0, view.SelectedIdentityForTest);

            // Enter navigates to selected row's path
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Enter"));
            DrainPendingUiJobs();
            Assert.Single(navigated);
            Assert.Equal(rows[0].Volume!.Path, navigated[0]);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    [Fact]
    public void DisappearingRow_ClearsMissingSelectionAndMoreMenu_WhilePreservingExistingIdentities()
    {
        var alpha = MakeNetworkVolume("Alpha Share", "/Volumes/Alpha", "smb://nas.local/Alpha", "smb:alpha");
        var beta = MakeNetworkVolume("Beta Share", "/Volumes/Beta", "smb://nas.local/Beta", "smb:beta");
        var gamma = MakeNetworkVolume("Gamma Share", "/Volumes/Gamma", "smb://nas.local/Gamma", "smb:gamma");
        var (view, volumes, navigated) = CreateHarness(alpha, beta, gamma);
        try
        {
            var initialRows = view.LocationsForTest;
            var alphaId = initialRows.Single(r => r.Name == "Alpha Share").Identity;
            var betaId = initialRows.Single(r => r.Name == "Beta Share").Identity;
            var gammaId = initialRows.Single(r => r.Name == "Gamma Share").Identity;

            // Select Gamma and open its popover via right-click
            var root = Assert.IsType<Div>(BuildNode(view));
            var gammaIndex = initialRows.ToList().FindIndex(r => r.Identity == gammaId);
            FindRowElements(root)[gammaIndex].OnPointerDown?.Invoke(CreatePointerEvent("pointerdown", button: PointerButtons.Right));
            Assert.Equal(gammaId, view.SelectedIdentityForTest);
            Assert.Equal(gammaId, view.MoreMenuIdentityForTest);

            // Remove unrelated Alpha -> Gamma selection & menu must remain intact
            volumes.MutableVolumes.Remove(alpha);
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Equal(gammaId, view.SelectedIdentityForTest);
            Assert.Equal(gammaId, view.MoreMenuIdentityForTest);
            Assert.Single(FindPopoverElements(root));
            Assert.Single(FindRowElements(root), el => HasClass(el, "selected"));

            // Now remove Gamma itself -> both _selectedIdentity and _moreMenuIdentity must clear
            volumes.MutableVolumes.Remove(gamma);
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Null(view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);
            Assert.Empty(FindPopoverElements(root));
            Assert.All(FindRowElements(root), el => Assert.False(HasClass(el, "selected")));

            // Enter / Shift+F10 with cleared selection do nothing; ArrowDown cleanly selects remaining Beta
            root.OnKeyDown?.Invoke(CreateKeyEvent("Enter"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("F10", KeyModifiers.Shift));
            DrainPendingUiJobs();
            Assert.Empty(navigated);
            Assert.Null(view.MoreMenuIdentityForTest);

            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            Assert.Equal(betaId, view.SelectedIdentityForTest);

            // Removing last remaining row via CollectRows() (LocationsForTest) also clears selection & menu
            root = Assert.IsType<Div>(BuildNode(view));
            root.OnKeyDown?.Invoke(CreateKeyEvent("F10", KeyModifiers.Shift));
            Assert.Equal(betaId, view.MoreMenuIdentityForTest);

            volumes.MutableVolumes.Clear();
            var emptyRows = view.LocationsForTest;
            Assert.Empty(emptyRows);
            Assert.Null(view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);

            // Empty build renders empty state and tolerates keyboard input safely
            root = Assert.IsType<Div>(BuildNode(view));
            Assert.Contains(LocalizationText.Get("network.empty"), CollectAllTexts(root));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowDown"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("ArrowUp"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Home"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("End"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Enter"));
            root.OnKeyDown?.Invoke(CreateKeyEvent("F10", KeyModifiers.Shift));
            root.OnKeyDown?.Invoke(CreateKeyEvent("Escape"));
            DrainPendingUiJobs();
            Assert.Null(view.SelectedIdentityForTest);
            Assert.Null(view.MoreMenuIdentityForTest);
            Assert.Empty(navigated);
        }
        finally
        {
            UnmountComponent(view);
        }
    }

    private static List<ElementNode> FindRowElements(Node root)
        => CollectElements(root).Where(el => HasClass(el, "net-row")).ToList();

    private static List<ElementNode> FindPopoverElements(Node root)
        => CollectElements(root).Where(el => HasClass(el, "net-row-popover-host")).ToList();

    private static bool HasClass(ElementNode el, string className)
    {
        var raw = el.Class.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        foreach (var token in raw.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, className, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static PointerEvent CreatePointerEvent(string type, PointerButtons button = default, int clickCount = 1)
    {
        var pe = new PointerEvent(type, false);
        SetPropertyOrBackingField(pe, nameof(PointerEvent.Button), button);
        SetPropertyOrBackingField(pe, nameof(PointerEvent.ClickCount), clickCount);
        return pe;
    }

    private static KeyEvent CreateKeyEvent(string key, KeyModifiers modifiers = default)
    {
        var type = typeof(KeyEvent);
        KeyEvent? instance = null;

        var ctors = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .OrderBy(c => c.GetParameters().Length)
            .ToArray();

        foreach (var ctor in ctors)
        {
            var ps = ctor.GetParameters();
            if (ps.Any(p => p.ParameterType == type))
                continue;
            var args = new object?[ps.Length];
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                if (p.HasDefaultValue)
                {
                    args[i] = p.DefaultValue;
                    continue;
                }
                var pt = p.ParameterType;
                var name = p.Name ?? "";
                if (pt == typeof(string))
                {
                    args[i] = name.Contains("key", StringComparison.OrdinalIgnoreCase)
                        ? key
                        : name.Contains("type", StringComparison.OrdinalIgnoreCase) ? "keydown" : key;
                }
                else if (pt == typeof(bool))
                {
                    args[i] = name.Contains("cancel", StringComparison.OrdinalIgnoreCase);
                }
                else if (pt == typeof(KeyModifiers))
                {
                    args[i] = modifiers;
                }
                else if (pt.IsValueType)
                {
                    args[i] = Activator.CreateInstance(pt);
                }
                else
                {
                    args[i] = null;
                }
            }

            try
            {
                instance = (KeyEvent)ctor.Invoke(args);
                break;
            }
            catch { }
        }

        if (instance == null)
            throw new InvalidOperationException("Unable to construct AwAUI.UI.KeyEvent.");

        SetPropertyOrBackingField(instance, "Type", "keydown");
        SetPropertyOrBackingField(instance, nameof(KeyEvent.Key), key);
        SetPropertyOrBackingField(instance, nameof(KeyEvent.Modifiers), modifiers);
        Assert.Equal(key, instance.Key);
        Assert.Equal(modifiers, instance.Modifiers);
        return instance;
    }

    private static void SetPropertyOrBackingField(object target, string propertyName, object? value)
    {
        for (var t = target.GetType(); t != null; t = t.BaseType)
        {
            var prop = t.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (prop != null)
            {
                var setter = prop.GetSetMethod(nonPublic: true);
                if (setter != null)
                {
                    setter.Invoke(target, [value]);
                    return;
                }
            }

            var backing = t.GetField($"<{propertyName}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (backing != null)
            {
                backing.SetValue(target, value);
                return;
            }
        }
    }

    private static Node BuildNode(Component comp)
        => (Node)(ComponentBuildMethod.Invoke(comp, null) ?? throw new InvalidOperationException("Build returned null"));

    private static void MountComponent(Component comp)
    {
        SetMountedFlag(comp, true);
        ComponentOnMountMethod.Invoke(comp, null);
    }

    private static void UnmountComponent(Component comp)
    {
        ComponentOnUnmountMethod.Invoke(comp, null);
        SetMountedFlag(comp, false);
    }

    private static void SetMountedFlag(Component comp, bool mounted)
    {
        var setter = ComponentIsMountedProp.GetSetMethod(nonPublic: true)
            ?? typeof(Component).GetProperty("Mounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true)
            ?? typeof(Component).GetProperty("_mounted", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetSetMethod(nonPublic: true);
        if (setter != null)
        {
            setter.Invoke(comp, [mounted]);
            return;
        }
        var field = typeof(Component).GetField("_isMounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("_mounted", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? typeof(Component).GetField("<IsMounted>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        field?.SetValue(comp, mounted);
    }

    private static List<string> CollectAllTexts(Node? node, bool expandChildren = true, int depth = 0)
    {
        var list = new List<string>();
        WalkTexts(node, list, expandChildren, depth);
        return list;
    }

    private static void WalkTexts(Node? node, List<string> texts, bool expandChildren, int depth)
    {
        if (node == null || depth > 32) return;
        if (node is Component comp)
        {
            if (expandChildren) WalkTexts(BuildNode(comp), texts, true, depth + 1);
            return;
        }
        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text)) texts.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content)) texts.Add(t.Content);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                WalkTexts(child, texts, expandChildren, depth + 1);
        }
    }

    private static List<ElementNode> CollectElements(Node? node, bool expandChildren = true, int depth = 0)
    {
        var list = new List<ElementNode>();
        WalkElements(node, list, expandChildren, depth);
        return list;
    }

    private static void WalkElements(Node? node, List<ElementNode> elements, bool expandChildren, int depth)
    {
        if (node == null || depth > 32) return;
        if (node is Component comp)
        {
            if (expandChildren) WalkElements(BuildNode(comp), elements, true, depth + 1);
            return;
        }
        if (node is ElementNode el)
        {
            elements.Add(el);
            foreach (var child in el.Children)
                WalkElements(child, elements, expandChildren, depth + 1);
        }
    }

    private static void DrainPendingUiJobs()
    {
        var field = typeof(Dispatcher).GetField("PendingBeforeAttach", BindingFlags.Static | BindingFlags.NonPublic);
        if (field?.GetValue(null) is ConcurrentQueue<Action> queue)
        {
            while (queue.TryDequeue(out var action))
            {
                try { action(); } catch { }
            }
        }
    }
}
