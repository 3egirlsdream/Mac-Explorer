using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using global::AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;
using AvaloniaKeyModifiers = Avalonia.Input.KeyModifiers;
using AwKeyEvent = global::AwAUI.UI.KeyEvent;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AwPhysicalKey = global::AwAUI.Platform.PhysicalKey;

namespace MacExplorer.AwAUI.Tests;

public sealed class ShortcutHintsTests
{
    private static AwKeyModifiers PrimaryAwModifier
        => OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;

    private static string PrimaryKeyName
        => OperatingSystem.IsMacOS() ? "Meta" : "Control";

    private static AwPhysicalKey PrimaryPhysicalKey
        => OperatingSystem.IsMacOS()
            ? TryPhysicalKey("MetaLeft", "SuperLeft", "OSLeft")
            : TryPhysicalKey("ControlLeft");

    private static AwPhysicalKey TryPhysicalKey(params string[] names)
    {
        foreach (var name in names)
        {
            if (Enum.TryParse<AwPhysicalKey>(name, ignoreCase: false, out var parsed))
                return parsed;
        }
        return default;
    }

    private static AwKeyEvent MakeKeyEvent(string key, AwPhysicalKey physicalKey, AwKeyModifiers modifiers)
    {
        var e = new AwKeyEvent("keydown");
        typeof(AwKeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        typeof(AwKeyEvent).GetProperty(nameof(e.PhysicalKey))!.SetValue(e, physicalKey);
        typeof(AwKeyEvent).GetProperty(nameof(e.Modifiers))!.SetValue(e, modifiers);
        return e;
    }

    [Fact]
    public void PublicTwoArgConstructor_StartsHiddenAndResetsCleanly()
    {
        var shortcuts = new FakeShortcutService();
        using var controller = new ShortcutHintController(shortcuts, static () => { });

        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        Assert.True(controller.IsWaiting);
        controller.Reset();
        Assert.False(controller.IsWaiting);
        Assert.Null(controller.Build());
    }

    [Fact]
    public void HoldPrimaryModifierFor700Ms_ShowsAndFadesInWithoutInterceptingKeys()
    {
        var shortcuts = new FakeShortcutService();
        long now = 1000;
        var invalidations = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            () => invalidations++,
            scopeProvider: null,
            viewportSizeProvider: () => (1280, 800),
            clock: () => now,
            enableTimer: false);

        var down = MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier);
        controller.HandleKeyDown(down);

        Assert.False(down.DefaultPrevented);
        Assert.True(controller.IsWaiting);
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        now = 1699;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        now = 1700;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);
        Assert.True(controller.IsShowing);
        Assert.Equal(0d, controller.Opacity, 3);
        Assert.Equal(ShortcutHintController.InitialOffsetY, controller.OffsetY, 3);
        Assert.True(invalidations > 0);

        now = 1780;
        controller.AdvanceAnimation();
        Assert.InRange(controller.Opacity, 0.5, 0.99);
        Assert.InRange(controller.OffsetY, 0.01, 5.99);

        now = 1860;
        controller.AdvanceAnimation();
        Assert.Equal(1d, controller.Opacity, 3);
        Assert.Equal(0d, controller.OffsetY, 3);

        var root = controller.Build();
        var card = FindByName(root, ShortcutHintView.OverlayElementName);
        Assert.NotNull(card);
        Assert.Contains("shortcut-hint", card!.Class.Text, StringComparison.Ordinal);
        Assert.Contains("opacity:1;", card.Style.Text, StringComparison.Ordinal);
        Assert.Contains("translateY(0px)", card.Style.Text, StringComparison.Ordinal);
        Assert.Contains("pointer-events:auto", card.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasePrimaryModifierBefore700Ms_CancelsPendingShow()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 500;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);

        var up = MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, AwKeyModifiers.None);
        controller.HandleKeyUp(up);
        Assert.False(up.DefaultPrevented);

        now = 1500;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.False(controller.IsWaiting);
        Assert.Null(controller.Build());
    }

    [Fact]
    public void PressingActionKeyWhileHoldingPrimaryModifier_CancelsUntilReleasedAndDoesNotIntercept()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));

        now = 250;
        var keyF = MakeKeyEvent("f", AwPhysicalKey.KeyF, PrimaryAwModifier);
        controller.HandleKeyDown(keyF);
        Assert.False(keyF.DefaultPrevented);

        now = 1200;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        // Releasing F while still holding primary modifier must not re-arm the hint.
        controller.HandleKeyUp(MakeKeyEvent("f", AwPhysicalKey.KeyF, PrimaryAwModifier));
        now = 2200;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);

        // Releasing primary modifier and holding it again re-arms the 700ms timer.
        controller.HandleKeyUp(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 2300;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 3000;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);
    }

    [Fact]
    public void PressingExtraModifier_SuppressesHold()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 300;
        controller.HandleKeyDown(MakeKeyEvent("Shift", TryPhysicalKey("ShiftLeft"), PrimaryAwModifier | AwKeyModifiers.Shift));

        now = 1500;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
    }

    [Fact]
    public void ReleasingPrimaryModifierWhenVisible_FadesOutOver120MsAndRemovesNode()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        var invalidations = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            () => invalidations++,
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();
        now = 860;
        controller.AdvanceAnimation();
        Assert.Equal(1d, controller.Opacity, 3);

        now = 1000;
        controller.HandleKeyUp(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        Assert.True(controller.IsVisible);
        Assert.False(controller.IsShowing);

        var fadingCard = FindByName(controller.Build(), ShortcutHintView.OverlayElementName);
        Assert.NotNull(fadingCard);
        Assert.Contains("pointer-events:none", fadingCard!.Style.Text, StringComparison.Ordinal);

        now = 1060;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);
        Assert.InRange(controller.Opacity, 0.01, 0.5);

        now = 1120;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
        Assert.True(invalidations >= 3);
    }

    [Fact]
    public void PressingNonModifierKeyWhenVisible_FadesOutWithoutIntercepting()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();
        now = 860;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);

        now = 900;
        var space = MakeKeyEvent(" ", AwPhysicalKey.Space, PrimaryAwModifier);
        controller.HandleKeyDown(space);
        Assert.False(space.DefaultPrevented);
        Assert.False(controller.IsShowing);

        now = 1020;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
    }

    [Fact]
    public void RecordingAndWindowFocusLoss_CancelImmediatelyAndSuppressWhileActive()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);

        using (shortcuts.BeginRecording(static (_, _) => { }))
        {
            Assert.False(controller.IsVisible);
            Assert.Null(controller.Build());

            now = 800;
            controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
            now = 1600;
            controller.AdvanceAnimation();
            Assert.False(controller.IsVisible);
        }

        // Window deactivation cancels and suppresses.
        now = 1700;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 2400;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);

        controller.SetWindowActive(false);
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        now = 2500;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 3300;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);

        controller.SetWindowActive(true);
        now = 3400;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 4100;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);

        controller.Reset();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
    }

    [Fact]
    public void HintsDisabledAndClearedBindings_AreHonoredDynamically()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        var invalidations = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            () => invalidations++,
            scopeProvider: null,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();
        Assert.True(controller.IsVisible);

        var pageSearchDef = shortcuts.Definitions.First(d => d.Id == ShortcutIds.PageSearch);
        var beforeText = CollectAllText(controller.Build());
        Assert.Contains(pageSearchDef.DisplayName, beforeText, StringComparison.Ordinal);

        Assert.True(shortcuts.TryClear(ShortcutIds.PageSearch, out _));
        var afterClearText = CollectAllText(controller.Build());
        Assert.DoesNotContain(pageSearchDef.DisplayName, afterClearText, StringComparison.Ordinal);

        shortcuts.HintsEnabled = false;
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        now = 800;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 1600;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.True(invalidations > 0);
    }

    [Fact]
    public void GroupsReadOnlyContextAndLocalization_MatchLegacyStructure()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            viewportSizeProvider: () => (1280, 800),
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();
        now = 860;
        controller.AdvanceAnimation();

        var tree = controller.Build();
        Assert.NotNull(tree);

        var groupTitles = FindAllByClass(tree!, "shortcut-group-title").Select(CollectAllText).ToList();
        Assert.Contains(LocalizationText.Get("搜索与页签"), groupTitles);
        Assert.Contains(LocalizationText.Get("文件操作"), groupTitles);
        Assert.Contains(LocalizationText.Get("系统与基础操作"), groupTitles);

        var readonlyRows = FindAllByClass(tree!, "readonly");
        Assert.NotEmpty(readonlyRows);

        var escapeDef = shortcuts.Definitions.First(d => d.Id == "fixed.escape");
        var expectedReadOnlyLabel = $"{escapeDef.DisplayName} · {escapeDef.DisplayContext}";
        var allNames = FindAllByClass(tree!, "shortcut-name");
        var escapeNameNode = allNames.FirstOrDefault(n => CollectAllText(n) == expectedReadOnlyLabel);
        Assert.NotNull(escapeNameNode);
        Assert.Equal(expectedReadOnlyLabel, escapeNameNode!.Attributes["title"]);

        var allKeys = FindAllByClass(tree!, "shortcut-keys").Select(CollectAllText).ToList();
        Assert.Contains("Esc", allKeys);
    }

    [Fact]
    public void ScopeFiltering_FiltersDefinitionsByActiveScopeAndPageResolver()
    {
        var shortcuts = new FakeShortcutService();
        var activeScope = ShortcutScope.Browser;
        long now = 0;
        using var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: () => activeScope,
            viewportSizeProvider: () => (1280, 800),
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();

        var renameDef = shortcuts.Definitions.First(d => d.Id == ShortcutIds.Rename);
        var gitCommitDef = shortcuts.Definitions.First(d => d.Id == ShortcutIds.GitCommit);
        var editorSaveDef = shortcuts.Definitions.First(d => d.Id == ShortcutIds.EditorSave);
        var copyFileDef = shortcuts.Definitions.First(d => d.Id == ShortcutIds.Copy);
        var escapeDef = shortcuts.Definitions.First(d => d.Id == "fixed.escape");

        var browserText = CollectAllText(controller.Build());
        Assert.Contains(renameDef.DisplayName, browserText, StringComparison.Ordinal);
        Assert.Contains(escapeDef.DisplayName, browserText, StringComparison.Ordinal);
        Assert.DoesNotContain(gitCommitDef.DisplayName, browserText, StringComparison.Ordinal);
        Assert.DoesNotContain(editorSaveDef.DisplayName, browserText, StringComparison.Ordinal);

        activeScope = ShortcutScope.Git;
        var gitText = CollectAllText(controller.Build());
        Assert.Contains(gitCommitDef.DisplayName, gitText, StringComparison.Ordinal);
        Assert.Contains(escapeDef.DisplayName, gitText, StringComparison.Ordinal);
        Assert.DoesNotContain(renameDef.DisplayName, gitText, StringComparison.Ordinal);
        Assert.DoesNotContain(editorSaveDef.DisplayName, gitText, StringComparison.Ordinal);

        activeScope = ShortcutScope.Editor | ShortcutScope.Text;
        var editorText = CollectAllText(controller.Build());
        Assert.Contains(editorSaveDef.DisplayName, editorText, StringComparison.Ordinal);
        Assert.DoesNotContain(renameDef.DisplayName, editorText, StringComparison.Ordinal);
        Assert.DoesNotContain(gitCommitDef.DisplayName, editorText, StringComparison.Ordinal);

        activeScope = ShortcutScope.Delivery;
        var deliveryText = CollectAllText(controller.Build());
        Assert.Contains(copyFileDef.DisplayName, deliveryText, StringComparison.Ordinal);
        Assert.DoesNotContain(renameDef.DisplayName, deliveryText, StringComparison.Ordinal);
        Assert.DoesNotContain(gitCommitDef.DisplayName, deliveryText, StringComparison.Ordinal);

        Assert.Equal(ShortcutScope.Browser, ShortcutHintController.ResolvePageScope("Files"));
        Assert.Equal(ShortcutScope.Git, ShortcutHintController.ResolvePageScope("Git"));
        Assert.Equal(ShortcutScope.Editor | ShortcutScope.Text, ShortcutHintController.ResolvePageScope("Editor"));
        Assert.Equal(ShortcutScope.Delivery, ShortcutHintController.ResolvePageScope("Files", isDeliveryOpen: true));
        Assert.Equal(ShortcutScope.Dialog, ShortcutHintController.ResolvePageScope("Files", isModalOpen: true));
        Assert.Equal(ShortcutScope.Text, ShortcutHintController.ResolvePageScope("Files", isTextInputFocused: true));
    }

    [Fact]
    public void ResponsiveColumnsAndDispose_BehaveAsExpected()
    {
        var shortcuts = new FakeShortcutService();
        long now = 0;
        var viewport = (Width: 1200d, Height: 800d);
        var controller = new ShortcutHintController(
            shortcuts,
            static () => { },
            scopeProvider: null,
            viewportSizeProvider: () => viewport,
            clock: () => now,
            enableTimer: false);

        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 700;
        controller.AdvanceAnimation();

        Assert.Equal(3, FindAllByClass(controller.Build()!, "shortcut-hint-column").Count);

        viewport = (700d, 700d);
        Assert.Equal(2, FindAllByClass(controller.Build()!, "shortcut-hint-column").Count);

        viewport = (480d, 600d);
        Assert.Equal(1, FindAllByClass(controller.Build()!, "shortcut-hint-column").Count);

        controller.Dispose();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());

        now = 2000;
        controller.HandleKeyDown(MakeKeyEvent(PrimaryKeyName, PrimaryPhysicalKey, PrimaryAwModifier));
        now = 3000;
        controller.AdvanceAnimation();
        Assert.False(controller.IsVisible);
        Assert.Null(controller.Build());
    }

    private static ElementNode? FindByName(Node? node, string name)
    {
        if (node is not ElementNode el)
            return null;
        if (el.Attributes["name"] == name)
            return el;
        foreach (var child in el.Children)
        {
            var found = FindByName(child, name);
            if (found != null)
                return found;
        }
        return null;
    }

    private static List<ElementNode> FindAllByClass(Node node, string className)
    {
        var results = new List<ElementNode>();
        Visit(node, className, results);
        return results;

        static void Visit(Node current, string cls, List<ElementNode> acc)
        {
            if (current is not ElementNode el)
                return;
            var classes = el.Class.Text;
            if (!string.IsNullOrEmpty(classes)
                && classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(cls, StringComparer.Ordinal))
            {
                acc.Add(el);
            }
            foreach (var child in el.Children)
                Visit(child, cls, acc);
        }
    }

    private static string CollectAllText(Node? node)
    {
        if (node == null)
            return string.Empty;
        if (node is ElementNode el)
            return string.Concat(el.Children.Select(CollectAllText));

        var type = node.GetType();
        var text = type.GetProperty("Text")?.GetValue(node) as string
            ?? type.GetProperty("Value")?.GetValue(node) as string
            ?? type.GetProperty("Content")?.GetValue(node) as string
            ?? node.ToString();
        return text ?? string.Empty;
    }

    private sealed class FakeShortcutService : IShortcutService
    {
        private readonly ShortcutService _inner = new(null);
        private bool _hintsEnabled = true;

        public FakeShortcutService()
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
        public bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict) => _inner.TrySet(id, binding, out error, out conflict);
        public bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error) => _inner.TrySetReplacingConflict(id, binding, out error);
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
        public IDisposable BeginRecording(Action<Key, AvaloniaKeyModifiers> capture) => _inner.BeginRecording(capture);
        public bool Capture(Key key, AvaloniaKeyModifiers modifiers) => _inner.Capture(key, modifiers);
    }
}
