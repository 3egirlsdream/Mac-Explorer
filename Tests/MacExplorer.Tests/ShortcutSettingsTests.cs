using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class ShortcutSettingsTests
{
    private static readonly KeyModifiers Primary = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private sealed class InMemoryShortcutService : IShortcutService, IDisposable
    {
        private readonly ShortcutService _inner = new(null);
        private bool _hintsEnabled = true;

        public InMemoryShortcutService()
        {
            _inner.Changed += () => Changed?.Invoke();
            _inner.RecordingChanged += () => RecordingChanged?.Invoke();
        }

        public event Action? Changed;
        public event Action? RecordingChanged;

        public IReadOnlyList<ShortcutDefinition> Definitions => _inner.Definitions;
        public IReadOnlyList<ShortcutBinding> GetBindings(string id) => _inner.GetBindings(id);
        public string GetDisplay(string id) => _inner.GetDisplay(id);
        public bool Matches(string id, KeyEventArgs e) => _inner.Matches(id, e);
        public bool TrySet(string id, ShortcutBinding binding, out string? error) => _inner.TrySet(id, binding, out error);
        public bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict)
            => _inner.TrySet(id, binding, out error, out conflict);
        public bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error)
            => _inner.TrySetReplacingConflict(id, binding, out error);
        public bool TryClear(string id, out string? error) => _inner.TryClear(id, out error);
        public bool TryReset(string id, out string? error) => _inner.TryReset(id, out error);
        public void ResetAll() => _inner.ResetAll();

        public bool HintsEnabled
        {
            get => _hintsEnabled;
            set
            {
                if (_hintsEnabled == value) return;
                _hintsEnabled = value;
                Changed?.Invoke();
            }
        }

        public bool IsRecording => _inner.IsRecording;
        public IDisposable BeginRecording(Action<Key, KeyModifiers> capture) => _inner.BeginRecording(capture);
        public bool Capture(Key key, KeyModifiers modifiers) => _inner.Capture(key, modifiers);
        public void Dispose() => _inner.Dispose();
    }

    private static IEnumerable<Div> Descendants(Node root)
    {
        if (root is Div d)
        {
            yield return d;
            foreach (var child in d.Children)
            {
                foreach (var nested in Descendants(child))
                    yield return nested;
            }
        }
    }

    private static IEnumerable<Span> SpanDescendants(Node root)
    {
        if (root is Span s)
        {
            yield return s;
            yield break;
        }
        if (root is Div d)
        {
            foreach (var child in d.Children)
            {
                foreach (var nested in SpanDescendants(child))
                    yield return nested;
            }
        }
    }

    private static CompactSwitchView? FindSwitch(Node root)
    {
        if (root is CompactSwitchView sw) return sw;
        if (root is Div d)
        {
            foreach (var child in d.Children)
            {
                var found = FindSwitch(child);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static Div FindByRole(Div root, string shortcutId, string role)
    {
        var match = Descendants(root).FirstOrDefault(d =>
            d.Attributes["data-shortcut-id"] == shortcutId
            && d.Attributes["data-role"] == role);
        Assert.NotNull(match);
        return match!;
    }

    private static Div? TryFindByRole(Div root, string shortcutId, string role)
        => Descendants(root).FirstOrDefault(d =>
            d.Attributes["data-shortcut-id"] == shortcutId
            && d.Attributes["data-role"] == role);

    private static Div FindGlobalByRole(Div root, string role)
    {
        var match = Descendants(root).FirstOrDefault(d =>
            d.Attributes["data-role"] == role);
        Assert.NotNull(match);
        return match!;
    }

    private static void Click(Div element)
    {
        Assert.NotNull(element.OnClick);
        element.OnClick!(null!);
    }

    private static KeyEvent CreateKeyboardEvent(string key, string eventType = "keydown",
        global::AwAUI.Platform.KeyModifiers modifiers = global::AwAUI.Platform.KeyModifiers.None)
    {
        var e = new KeyEvent(eventType);
        typeof(KeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        typeof(KeyEvent).GetProperty(nameof(e.Modifiers))!.SetValue(e, modifiers);
        return e;
    }

    [Theory]
    [InlineData("Enter")]
    [InlineData(" ")]
    [InlineData("Space")]
    public void MainKey_KeyboardActivatesOnRelease_AndBlurCancelsWithoutChangingBinding(string key)
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        var initial = svc.GetBindings(ShortcutIds.PageSearch).ToArray();
        var main = FindByRole(ctrl.Build(dark: false), ShortcutIds.PageSearch, "key");
        Assert.Equal(0, main.TabIndex);
        Assert.Equal("button", main.Attributes["role"]);
        Assert.Equal("false", main.Attributes["aria-pressed"]);

        var down = CreateKeyboardEvent(key);
        main.OnKeyDown!(down);
        Assert.True(down.DefaultPrevented);
        Assert.True(down.IsPropagationStopped);
        Assert.False(svc.IsRecording); // the activating press cannot record itself
        // A render before release may replace the virtual node, but the armed controller survives it.
        main = FindByRole(ctrl.Build(dark: false), ShortcutIds.PageSearch, "key");
        var up = CreateKeyboardEvent(key, "keyup");
        main.OnKeyUp!(up);
        Assert.True(up.DefaultPrevented);
        Assert.True(up.IsPropagationStopped);
        Assert.True(svc.IsRecording);
        Assert.Equal(ShortcutIds.PageSearch, ctrl.RecordingId);
        main = FindByRole(ctrl.Build(dark: false), ShortcutIds.PageSearch, "key");
        Assert.Equal("true", main.Attributes["aria-pressed"]);
        // Another row's blur must not cancel the owner of the recording.
        FindByRole(ctrl.Build(dark: false), ShortcutIds.NewTab, "key").OnBlur!(new FocusEvent("blur", false));
        Assert.True(svc.IsRecording);
        main.OnBlur!(new FocusEvent("blur", false));
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);
        Assert.Equal(initial, svc.GetBindings(ShortcutIds.PageSearch));
    }

    [Fact]
    public void MainKey_BlurBeforeReleaseAndModifiedGestureDoNotArmRecording()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        var main = FindByRole(ctrl.Build(dark: false), ShortcutIds.PageSearch, "key");
        main.OnKeyDown!(CreateKeyboardEvent("Enter"));
        main.OnBlur!(new FocusEvent("blur", false));
        main.OnKeyUp!(CreateKeyboardEvent("Enter", "keyup"));
        Assert.False(svc.IsRecording);

        var modified = CreateKeyboardEvent("Enter", modifiers: global::AwAUI.Platform.KeyModifiers.Control);
        main.OnKeyDown!(modified);
        main.OnKeyUp!(CreateKeyboardEvent("Enter", "keyup", global::AwAUI.Platform.KeyModifiers.Control));
        Assert.False(svc.IsRecording);
        Assert.False(modified.DefaultPrevented);
        main.OnKeyDown!(CreateKeyboardEvent("a"));
        main.OnKeyUp!(CreateKeyboardEvent("a", "keyup"));
        Assert.False(svc.IsRecording);
    }

    [Theory]
    [InlineData("Enter")]
    [InlineData(" ")]
    public void ModifierAndRowActions_AreKeyboardAccessible_AndDisabledControlsAreNotFocusable(string key)
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        var altRole = OperatingSystem.IsMacOS() ? "modifier-option" : "modifier-alt";
        var first = ctrl.Build(dark: false);
        var alt = FindByRole(first, ShortcutIds.PageSearch, altRole);
        Assert.Equal("button", alt.Attributes["role"]);
        Assert.Equal("false", alt.Attributes["aria-pressed"]);
        Assert.Equal("false", alt.Attributes["aria-disabled"]);
        Assert.Equal(0, alt.TabIndex);
        var evt = CreateKeyboardEvent(key);
        alt.OnKeyDown!(evt);
        Assert.True(evt.DefaultPrevented);
        Assert.True(evt.IsPropagationStopped);
        Assert.Equal(new ShortcutBinding(Key.F, Primary | KeyModifiers.Alt), Assert.Single(svc.GetBindings(ShortcutIds.PageSearch)));
        var second = ctrl.Build(dark: false);
        Assert.Equal("true", FindByRole(second, ShortcutIds.PageSearch, altRole).Attributes["aria-pressed"]);
        FindByRole(second, ShortcutIds.PageSearch, "clear").OnKeyDown!(CreateKeyboardEvent(key));
        Assert.Empty(svc.GetBindings(ShortcutIds.PageSearch));
        var cleared = ctrl.Build(dark: false);
        var disabled = FindByRole(cleared, ShortcutIds.PageSearch, altRole);
        Assert.Null(disabled.TabIndex);
        Assert.Null(disabled.OnKeyDown);
        Assert.Equal("true", disabled.Attributes["aria-disabled"]);
        Assert.Null(FindByRole(cleared, ShortcutIds.PageSearch, "clear").OnKeyDown);
        var reset = FindByRole(cleared, ShortcutIds.PageSearch, "reset");
        Assert.Equal(0, reset.TabIndex);
        reset.OnKeyDown!(CreateKeyboardEvent(key));
        Assert.Equal(new ShortcutBinding(Key.F, Primary), Assert.Single(svc.GetBindings(ShortcutIds.PageSearch)));
    }

    [Fact]
    public void Build_RendersAll48EditableActionsAndReadOnlyGroups()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        var tree = ctrl.Build(dark: false);

        var editableDefs = svc.Definitions.Where(d => d.IsEditable).ToList();
        var readOnlyDefs = svc.Definitions.Where(d => !d.IsEditable).ToList();
        Assert.Equal(48, editableDefs.Count);
        Assert.NotEmpty(readOnlyDefs);

        // All groups (including read-only group "系统与基础操作") are rendered in order
        var renderedGroups = Descendants(tree)
            .Where(d => d.Attributes["data-shortcut-group"] != null)
            .Select(d => d.Attributes["data-shortcut-group"])
            .ToList();
        var expectedGroups = svc.Definitions.Select(d => d.Group).Distinct().ToList();
        Assert.Equal(expectedGroups, renderedGroups);
        Assert.Contains("系统与基础操作", renderedGroups);

        // Every editable action has key pill, modifiers, clear, and reset buttons
        foreach (var def in editableDefs)
        {
            var keyBtn = FindByRole(tree, def.Id, "key");
            Assert.NotNull(keyBtn.OnClick);
            Assert.NotNull(TryFindByRole(tree, def.Id, "clear"));
            Assert.NotNull(TryFindByRole(tree, def.Id, "reset"));
        }

        // Every read-only action has a disabled readonly-key pill, no modifiers, no clear/reset, and cannot record
        foreach (var def in readOnlyDefs)
        {
            var roBtn = FindByRole(tree, def.Id, "readonly-key");
            Assert.Null(roBtn.OnClick);
            Assert.Null(TryFindByRole(tree, def.Id, "key"));
            Assert.Null(TryFindByRole(tree, def.Id, "clear"));
            Assert.Null(TryFindByRole(tree, def.Id, "reset"));

            var expectedDisplay = string.Join(" / ", svc.GetBindings(def.Id).Select(b => b.Display));
            Assert.Equal(expectedDisplay, roBtn.Attributes["data-label"]);

            ctrl.StartRecording(def.Id);
            Assert.False(svc.IsRecording);
            Assert.False(ctrl.IsRecording);
        }
    }

    [Fact]
    public void Recording_UsesIShortcutServiceBeginRecording_IgnoresBareModifiers_AndAppliesCapturedChord()
    {
        using var svc = new InMemoryShortcutService();
        var invalidations = 0;
        var ctrl = new ShortcutSettingsController(svc, () => invalidations++);
        ctrl.Attach();

        try
        {
            var tree = ctrl.Build(dark: false);
            Click(FindByRole(tree, ShortcutIds.PageSearch, "key"));

            Assert.True(svc.IsRecording);
            Assert.Equal(ShortcutIds.PageSearch, ctrl.RecordingId);

            var recordingTree = ctrl.Build(dark: false);
            var recordingPill = FindByRole(recordingTree, ShortcutIds.PageSearch, "key");
            Assert.Contains("recording", recordingPill.Class.Text ?? string.Empty);
            Assert.Equal(LocalizationText.Get("按键…"), recordingPill.Attributes["data-label"]);

            // Bare modifier key must not finish recording or alter binding
            Assert.True(svc.Capture(Key.LWin, KeyModifiers.Meta));
            Assert.True(svc.IsRecording);

            // Capture through IShortcutService (root window CaptureRecording path)
            var expectedMods = Primary | KeyModifiers.Alt;
            Assert.True(svc.Capture(Key.J, expectedMods));

            Assert.False(svc.IsRecording);
            Assert.Null(ctrl.RecordingId);
            var updated = Assert.Single(svc.GetBindings(ShortcutIds.PageSearch));
            Assert.Equal(new ShortcutBinding(Key.J, expectedMods), updated);

            var afterTree = ctrl.Build(dark: false);
            Assert.Equal("J", FindByRole(afterTree, ShortcutIds.PageSearch, "key").Attributes["data-label"]);
            var primaryRole = OperatingSystem.IsMacOS() ? "modifier-cmd" : "modifier-ctrl";
            var altRole = OperatingSystem.IsMacOS() ? "modifier-option" : "modifier-alt";
            Assert.Equal("true", FindByRole(afterTree, ShortcutIds.PageSearch, primaryRole).Attributes["data-active"]);
            Assert.Equal("true", FindByRole(afterTree, ShortcutIds.PageSearch, altRole).Attributes["data-active"]);
            Assert.True(invalidations > 0);
        }
        finally
        {
            ctrl.Detach();
        }
    }

    [Fact]
    public void Recording_ReleasedOnEscape_SectionSwitch_FocusLoss_WindowDeactivation_AndDetach()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        ctrl.Attach();

        var original = svc.GetBindings(ShortcutIds.PageSearch).ToArray();

        // 1. Escape via IShortcutService.Capture
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);
        Assert.True(svc.Capture(Key.Escape, KeyModifiers.None));
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);
        Assert.Equal(original, svc.GetBindings(ShortcutIds.PageSearch));

        // 2. Switching settings section
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);
        ctrl.OnSectionDeactivated();
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);

        // 3. Focus loss (clicking outside recording pill)
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);
        ctrl.OnFocusLost();
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);

        // 4. Window deactivation
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);
        ctrl.OnWindowDeactivated();
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);

        // 5. Unmount / Detach
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);
        ctrl.Detach();
        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.RecordingId);
    }

    [Fact]
    public void Clear_DisablesClearAndModifiers_AndResetRestoresDefault()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        var defaultBindings = svc.GetBindings(ShortcutIds.PageSearch).ToArray();
        var tree = ctrl.Build(dark: false);
        Click(FindByRole(tree, ShortcutIds.PageSearch, "clear"));

        Assert.Empty(svc.GetBindings(ShortcutIds.PageSearch));

        var clearedTree = ctrl.Build(dark: false);
        var keyBtn = FindByRole(clearedTree, ShortcutIds.PageSearch, "key");
        Assert.Equal(LocalizationText.Get("未设置"), keyBtn.Attributes["data-label"]);
        Assert.Contains("unbound", keyBtn.Class.Text ?? string.Empty);

        var clearBtn = FindByRole(clearedTree, ShortcutIds.PageSearch, "clear");
        Assert.Null(clearBtn.OnClick);
        Assert.Contains("disabled", clearBtn.Class.Text ?? string.Empty);

        var shiftBtn = FindByRole(clearedTree, ShortcutIds.PageSearch, "modifier-shift");
        Assert.Null(shiftBtn.OnClick);
        Assert.Contains("disabled", shiftBtn.Class.Text ?? string.Empty);

        // Reset restores default binding and re-enables controls
        Click(FindByRole(clearedTree, ShortcutIds.PageSearch, "reset"));
        Assert.Equal(defaultBindings, svc.GetBindings(ShortcutIds.PageSearch));

        var restoredTree = ctrl.Build(dark: false);
        Assert.NotNull(FindByRole(restoredTree, ShortcutIds.PageSearch, "clear").OnClick);
        Assert.NotNull(FindByRole(restoredTree, ShortcutIds.PageSearch, "modifier-shift").OnClick);
    }

    [Fact]
    public void Conflict_EditableShowsReplaceAction_AndReplacingReassignsShortcut()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        var newTabBinding = svc.GetBindings(ShortcutIds.NewTab).First();
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.Capture(newTabBinding.Key, newTabBinding.Modifiers));

        // Conflict keeps recording active and shows inline error + replace button
        Assert.True(svc.IsRecording);
        Assert.NotNull(ctrl.GetRowError(ShortcutIds.PageSearch));
        Assert.True(ctrl.HasPendingConflict(ShortcutIds.PageSearch));

        var conflictTree = ctrl.Build(dark: false);
        var replaceBtn = FindByRole(conflictTree, ShortcutIds.PageSearch, "replace-conflict");
        Assert.Equal(LocalizationText.Get("解除对方并应用"), replaceBtn.Attributes["data-label"]);

        Click(replaceBtn);

        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.GetRowError(ShortcutIds.PageSearch));
        Assert.Equal(newTabBinding, Assert.Single(svc.GetBindings(ShortcutIds.PageSearch)));
        Assert.Empty(svc.GetBindings(ShortcutIds.NewTab));

        var resolvedTree = ctrl.Build(dark: false);
        Assert.Null(TryFindByRole(resolvedTree, ShortcutIds.PageSearch, "error-row"));

        // Resetting the displaced shortcut surfaces a conflict error instead of silently overwriting
        Click(FindByRole(resolvedTree, ShortcutIds.NewTab, "reset"));
        Assert.NotNull(ctrl.GetRowError(ShortcutIds.NewTab));
        Assert.Empty(svc.GetBindings(ShortcutIds.NewTab));
        var resetConflictTree = ctrl.Build(dark: false);
        Assert.NotNull(TryFindByRole(resetConflictTree, ShortcutIds.NewTab, "error-row"));
        Assert.Null(TryFindByRole(resetConflictTree, ShortcutIds.NewTab, "replace-conflict"));
    }

    [Fact]
    public void Conflict_WithReadOnlyShortcut_ShowsErrorWithoutReplaceButton()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        var lockedBinding = svc.GetBindings("native.quit").First();
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.Capture(lockedBinding.Key, lockedBinding.Modifiers));

        Assert.NotNull(ctrl.GetRowError(ShortcutIds.PageSearch));
        Assert.False(ctrl.HasPendingConflict(ShortcutIds.PageSearch));

        var tree = ctrl.Build(dark: false);
        var errorRow = FindByRole(tree, ShortcutIds.PageSearch, "error-row");
        Assert.NotEmpty(SpanDescendants(errorRow));
        Assert.Null(TryFindByRole(tree, ShortcutIds.PageSearch, "replace-conflict"));
    }

    [Fact]
    public void ModifierToggle_UpdatesModifiers_AndSurfacesConflictWhenColliding()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        // Toggle Alt/Option on PageSearch (Cmd+F -> Cmd+Alt+F -> Cmd+F)
        var altRole = OperatingSystem.IsMacOS() ? "modifier-option" : "modifier-alt";
        var tree = ctrl.Build(dark: false);
        Click(FindByRole(tree, ShortcutIds.PageSearch, altRole));
        Assert.Equal(new ShortcutBinding(Key.F, Primary | KeyModifiers.Alt), Assert.Single(svc.GetBindings(ShortcutIds.PageSearch)));

        var afterAltTree = ctrl.Build(dark: false);
        Click(FindByRole(afterAltTree, ShortcutIds.PageSearch, altRole));
        Assert.Equal(new ShortcutBinding(Key.F, Primary), Assert.Single(svc.GetBindings(ShortcutIds.PageSearch)));

        // Toggle Shift on PageSearch (Cmd+F -> Cmd+Shift+F) collides with GlobalSearch alias Cmd+Shift+F
        var baseTree = ctrl.Build(dark: false);
        Click(FindByRole(baseTree, ShortcutIds.PageSearch, "modifier-shift"));
        Assert.NotNull(ctrl.GetRowError(ShortcutIds.PageSearch));
        Assert.True(ctrl.HasPendingConflict(ShortcutIds.PageSearch));

        var conflictTree = ctrl.Build(dark: false);
        Assert.NotNull(TryFindByRole(conflictTree, ShortcutIds.PageSearch, "replace-conflict"));
    }

    [Fact]
    public void ResetAll_RestoresAllDefaults_ClearsErrors_AndStopsRecording()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        var defaultPageSearch = svc.GetBindings(ShortcutIds.PageSearch).ToArray();
        var defaultNewTab = svc.GetBindings(ShortcutIds.NewTab).ToArray();

        ctrl.ClearShortcut(ShortcutIds.NewTab);
        ctrl.ToggleModifier(ShortcutIds.PageSearch, KeyModifiers.Alt);
        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);

        var tree = ctrl.Build(dark: false);
        Click(FindGlobalByRole(tree, "reset-all"));

        Assert.False(svc.IsRecording);
        Assert.Null(ctrl.GetRowError(ShortcutIds.PageSearch));
        Assert.Equal(defaultPageSearch, svc.GetBindings(ShortcutIds.PageSearch));
        Assert.Equal(defaultNewTab, svc.GetBindings(ShortcutIds.NewTab));
    }

    [Fact]
    public void GlobalHintsToggle_UpdatesHintsEnabled_AndCancelsActiveRecording()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.True(svc.IsRecording);

        var tree = ctrl.Build(dark: false);
        var hintsRow = FindGlobalByRole(tree, "hints-row");
        var expectedLabel = LocalizationText.Get(OperatingSystem.IsMacOS() ? "长按 Cmd 显示快捷键提示" : "长按 Ctrl 显示快捷键提示");
        Assert.Equal(expectedLabel, hintsRow.Attributes["data-label"]);
        Assert.Contains("700", hintsRow.Attributes["title"]);

        var toggle = FindSwitch(hintsRow);
        Assert.NotNull(toggle);
        Assert.True(toggle!.IsChecked);
        Assert.NotNull(toggle.OnToggle);

        toggle.OnToggle!(false);
        Assert.False(svc.HintsEnabled);
        Assert.False(svc.IsRecording);

        var updatedTree = ctrl.Build(dark: false);
        var updatedToggle = FindSwitch(FindGlobalByRole(updatedTree, "hints-row"));
        Assert.NotNull(updatedToggle);
        Assert.False(updatedToggle!.IsChecked);
    }

    [Fact]
    public void SwitchingRecordingTarget_ReplacesPreviousSessionAndAppliesToNewTarget()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });

        var originalPageSearch = svc.GetBindings(ShortcutIds.PageSearch).ToArray();

        ctrl.StartRecording(ShortcutIds.PageSearch);
        Assert.Equal(ShortcutIds.PageSearch, ctrl.RecordingId);

        ctrl.StartRecording(ShortcutIds.NewTab);
        Assert.Equal(ShortcutIds.NewTab, ctrl.RecordingId);
        Assert.True(svc.IsRecording);

        var targetBinding = new ShortcutBinding(Key.Y, Primary | KeyModifiers.Alt);
        Assert.True(svc.Capture(targetBinding.Key, targetBinding.Modifiers));

        Assert.False(svc.IsRecording);
        Assert.Equal(originalPageSearch, svc.GetBindings(ShortcutIds.PageSearch));
        Assert.Equal(targetBinding, Assert.Single(svc.GetBindings(ShortcutIds.NewTab)));
    }

    [Fact]
    public void Build_MatchesLegacyRowKeySizesOpacityAndFocusRingRules()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        var tree = ctrl.Build(dark: false);
        var primaryRole = OperatingSystem.IsMacOS() ? "modifier-cmd" : "modifier-ctrl";

        var row = Descendants(tree).Single(d =>
            d.Attributes["data-shortcut-id"] == ShortcutIds.PageSearch
            && d.Attributes["data-editable"] == "true");
        Assert.Contains("min-height:40px;", row.Style.Text, StringComparison.Ordinal);

        var key = FindByRole(tree, ShortcutIds.PageSearch, "key");
        Assert.Contains("min-width:52px;", key.Style.Text, StringComparison.Ordinal);
        Assert.Contains("height:30px;", key.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("box-shadow", key.Style.Text ?? string.Empty, StringComparison.Ordinal);

        var activeModifier = FindByRole(tree, ShortcutIds.PageSearch, primaryRole);
        Assert.Contains("min-width:30px;", activeModifier.Style.Text, StringComparison.Ordinal);
        Assert.Contains("height:30px;", activeModifier.Style.Text, StringComparison.Ordinal);
        Assert.Contains("opacity:1;", activeModifier.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("box-shadow", activeModifier.Style.Text ?? string.Empty, StringComparison.Ordinal);

        var inactiveModifier = FindByRole(tree, ShortcutIds.PageSearch, "modifier-shift");
        Assert.Contains("opacity:0.45;", inactiveModifier.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("box-shadow", inactiveModifier.Style.Text ?? string.Empty, StringComparison.Ordinal);

        var readonlyId = svc.Definitions.First(d => !d.IsEditable).Id;
        var readonlyKey = FindByRole(tree, readonlyId, "readonly-key");
        Assert.Contains("min-width:96px;", readonlyKey.Style.Text, StringComparison.Ordinal);
        Assert.Contains("height:30px;", readonlyKey.Style.Text, StringComparison.Ordinal);

        var shortcutCss = AppStyleSheets.Registered
            .Select(sheet => sheet.Text)
            .FirstOrDefault(text => text.Contains(".btn.shortcut-main-key:focus-visible", StringComparison.Ordinal)) ?? string.Empty;
        Assert.Contains(".btn.shortcut-modifier:focus-visible", shortcutCss, StringComparison.Ordinal);
        Assert.Contains("box-shadow: var(--focus-outline-shadow);", shortcutCss, StringComparison.Ordinal);
    }

    [Fact]
    public void UnboundModifier_StartsRecording_AndRequestsMainKeyFocus()
    {
        using var svc = new InMemoryShortcutService();
        var ctrl = new ShortcutSettingsController(svc, static () => { });
        string? focusedId = null;
        ctrl.OnShortcutKeyFocusRequestedForTest = id => focusedId = id;

        ctrl.ClearShortcut(ShortcutIds.PageSearch);
        Assert.Empty(svc.GetBindings(ShortcutIds.PageSearch));

        ctrl.ToggleModifier(ShortcutIds.PageSearch, KeyModifiers.Alt);
        Assert.True(svc.IsRecording);
        Assert.Equal(ShortcutIds.PageSearch, ctrl.RecordingId);
        Assert.Equal(ShortcutIds.PageSearch, focusedId);

        ctrl.CancelRecording();
    }

    [Fact]
    public void Attach_PrefersResolvedOwningWindow_OverGlobalMainWindow()
    {
        using var svc = new InMemoryShortcutService();
        var owner = new Window();
        var ctrl = new ShortcutSettingsController(svc, static () => { }, () => owner);

        try
        {
            ctrl.Attach();
            Assert.Same(owner, ctrl.AttachedWindowForTesting);

            var explicitOwner = new Window();
            ctrl.Attach(explicitOwner);
            Assert.Same(explicitOwner, ctrl.AttachedWindowForTesting);
        }
        finally
        {
            ctrl.Detach();
        }

        Assert.Null(ctrl.AttachedWindowForTesting);
    }
}
