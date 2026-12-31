using Input = global::AwAUI.UI.Input;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AwA.Arc;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Search;
using MacExplorer.Styles;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[CollectionDefinition("AwModalHost", DisableParallelization = true)]
public sealed class AwModalHostCollectionDefinition { }

[Collection("AwModalHost")]
public sealed class DialogKeysTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    public DialogKeysTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static FileSystemEntry MakeEntry(string path, bool isDir = false, long size = 256) => new()
    {
        Name = System.IO.Path.GetFileName(path.TrimEnd('/')),
        FullPath = path,
        IsDirectory = isDir,
        Extension = isDir ? "" : System.IO.Path.GetExtension(path),
        Size = size,
        LastModified = DateTime.UtcNow
    };

    private static FileConflict MakeConflict(bool srcDir = false, bool dstDir = false, bool canReplace = true) =>
        new(
            MakeEntry(srcDir ? "/tmp/src/Item" : "/tmp/src/Report.txt", isDir: srcDir, size: 1024),
            MakeEntry(dstDir ? "/tmp/dst/Item" : "/tmp/dst/Report.txt", isDir: dstDir, size: 512),
            IsMove: false,
            IsRemote: false)
        {
            CanReplace = canReplace
        };

    // ── Synthetic DOM focus harness built directly from real AwModalOverlay.Build() nodes ──

    private sealed class BuiltFocusNode : IModalFocusNode
    {
        private readonly ModalFocusHarness _harness;
        public string Id { get; }
        public ElementNode? SourceNode { get; }
        public bool IsFocusable { get; }
        public bool IsTextInput { get; }
        public bool IsSingleLineTextInput { get; }
        public bool IsMultilineTextInput { get; }
        public bool IsInsideModal { get; }
        public bool IsInSubmenu { get; }
        public bool IsInitialFocus { get; }
        public bool IsPrimary { get; }
        private readonly ModalInteractiveKind? _kind;
        private readonly Action? _activate;

        public BuiltFocusNode(
            ModalFocusHarness harness,
            string id,
            ElementNode? sourceNode,
            bool isFocusable,
            bool isInsideModal,
            bool isInSubmenu = false,
            bool isTextInput = false,
            bool isSingleLine = false,
            bool isMultiline = false,
            bool isInitialFocus = false,
            bool isPrimary = false,
            ModalInteractiveKind? kind = null,
            Action? activate = null)
        {
            _harness = harness;
            Id = id;
            SourceNode = sourceNode;
            IsFocusable = isFocusable;
            IsInsideModal = isInsideModal;
            IsInSubmenu = isInSubmenu;
            IsTextInput = isTextInput;
            IsSingleLineTextInput = isSingleLine;
            IsMultilineTextInput = isMultiline;
            IsInitialFocus = isInitialFocus;
            IsPrimary = isPrimary;
            _kind = kind;
            _activate = activate;
        }

        public bool IsFocused => ReferenceEquals(_harness.Focused, this);

        public bool IsInteractive(out ModalInteractiveKind kind, out Action? activate)
        {
            if (_kind.HasValue && _activate != null)
            {
                kind = _kind.Value;
                activate = _activate;
                return true;
            }
            kind = default;
            activate = null;
            return false;
        }

        public bool IsSameOrAncestorOf(IModalFocusNode? other) => ReferenceEquals(this, other);

        public void Focus() => _harness.Focused = this;
    }

    private sealed class ModalFocusHarness : IModalFocusContext
    {
        private readonly AwModalOverlay _overlay = new();
        public List<ElementNode> AllNodes { get; } = [];
        public List<BuiltFocusNode> Focusables { get; } = [];
        public BuiltFocusNode OutsideFileList { get; }
        public BuiltFocusNode Container { get; private set; } = null!;
        public BuiltFocusNode? Focused { get; set; }
        public BuiltFocusNode? TargetOverride { get; set; }

        public ModalFocusHarness()
        {
            OutsideFileList = new BuiltFocusNode(this, "file-list-canvas", null, isFocusable: true, isInsideModal: false);
            Focused = OutsideFileList;
        }

        public void Rebuild(bool applyInitialFocus = false)
        {
            var prevFocusedId = Focused?.Id;
            AllNodes.Clear();
            Focusables.Clear();
            Container = new BuiltFocusNode(this, "modal-card", null, isFocusable: true, isInsideModal: true);

            var tree = BuildNode(_overlay);
            WalkNode(tree, inSubmenu: false, depth: 0);

            if (applyInitialFocus)
            {
                Focused = ResolveInitialFocus();
            }
            else if (prevFocusedId != null && prevFocusedId != OutsideFileList.Id)
            {
                Focused = Focusables.FirstOrDefault(f => f.Id == prevFocusedId) ?? Container;
            }
        }

        private BuiltFocusNode ResolveInitialFocus()
        {
            var explicitAuto = Focusables.FirstOrDefault(f => f.IsInitialFocus);
            if (explicitAuto != null) return explicitAuto;
            var firstInput = Focusables.FirstOrDefault(f => f.IsTextInput);
            if (firstInput != null) return firstInput;
            var firstPrimary = Focusables.FirstOrDefault(f => f.IsPrimary);
            if (firstPrimary != null) return firstPrimary;
            return Focusables.FirstOrDefault() ?? Container;
        }

        private void WalkNode(Node? node, bool inSubmenu, int depth)
        {
            if (node == null || depth > 40) return;
            if (node is CodeEditor)
            {
                Focusables.Add(new BuiltFocusNode(
                    this,
                    $"code-editor:{Focusables.Count}",
                    null,
                    isFocusable: true,
                    isInsideModal: true,
                    isInSubmenu: inSubmenu,
                    isTextInput: true,
                    isSingleLine: false,
                    isMultiline: true));
                return;
            }
            if (node is Component comp)
            {
                WalkNode(BuildNode(comp), inSubmenu, depth + 1);
                return;
            }

            if (node is ElementNode el)
            {
                AllNodes.Add(el);
                var role = el.Attributes["role"] ?? string.Empty;
                var dataRole = el.Attributes["data-role"] ?? string.Empty;
                var dataAction = el.Attributes["data-action"] ?? string.Empty;
                var isDialogCard = role == "dialog";
                var nextInSubmenu = inSubmenu || role == "menu" || dataRole == "conflict-replace-menu";

                if (el is TextArea)
                {
                    Focusables.Add(new BuiltFocusNode(
                        this,
                        !string.IsNullOrEmpty(dataAction) ? dataAction : $"textarea:{Focusables.Count}",
                        el,
                        isFocusable: true,
                        isInsideModal: true,
                        isInSubmenu: nextInSubmenu,
                        isTextInput: true,
                        isSingleLine: false,
                        isMultiline: true));
                }
                else if (el is Input inp)
                {
                    var id = !string.IsNullOrEmpty(inp.Placeholder) ? $"input:{inp.Placeholder}" : $"input:{Focusables.Count}";
                    Focusables.Add(new BuiltFocusNode(
                        this,
                        id,
                        el,
                        isFocusable: true,
                        isInsideModal: true,
                        isInSubmenu: nextInSubmenu,
                        isTextInput: true,
                        isSingleLine: true,
                        isMultiline: false));
                }
                else if (el is Div div && !isDialogCard && div.TabIndex >= 0)
                {
                    var cls = div.Class.Text ?? string.Empty;
                    var textLabel = ExtractInnerText(div);
                    var id = !string.IsNullOrEmpty(dataAction)
                        ? dataAction
                        : (!string.IsNullOrEmpty(dataRole)
                            ? dataRole
                            : (!string.IsNullOrEmpty(textLabel) ? textLabel : $"div:{Focusables.Count}"));

                    var kind = role switch
                    {
                        "checkbox" => ModalInteractiveKind.Checkbox,
                        "switch" => ModalInteractiveKind.Toggle,
                        "menuitem" => ModalInteractiveKind.MenuItem,
                        _ => ModalInteractiveKind.Button
                    };
                    var isAutoFocus = string.Equals(div.Attributes["data-autofocus"], "true", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(div.Attributes["data-default"], "true", StringComparison.OrdinalIgnoreCase);
                    var isPrimary = cls.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("primary");
                    var click = div.OnClick;
                    Action? activate = click != null ? () => click(null!) : null;

                    Focusables.Add(new BuiltFocusNode(
                        this,
                        id,
                        el,
                        isFocusable: true,
                        isInsideModal: true,
                        isInSubmenu: nextInSubmenu,
                        isInitialFocus: isAutoFocus,
                        isPrimary: isPrimary,
                        kind: kind,
                        activate: activate));
                }

                foreach (var child in el.Children)
                    WalkNode(child, nextInSubmenu, depth + 1);
            }
        }

        private static string ExtractInnerText(ElementNode el)
        {
            foreach (var ch in el.Children)
            {
                if (ch is TextNode tn && !string.IsNullOrWhiteSpace(tn.Text))
                    return tn.Text.Trim();
                if (ch is Text t && !string.IsNullOrWhiteSpace(t.Content))
                    return t.Content.Trim();
                if (ch is ElementNode childEl)
                {
                    var nested = ExtractInnerText(childEl);
                    if (!string.IsNullOrEmpty(nested)) return nested;
                }
            }
            return string.Empty;
        }

        public IModalFocusNode? FocusedNode => Focused;
        public IModalFocusNode? TargetNode => TargetOverride ?? Focused;
        public IModalFocusNode? InitialFocusNode => ResolveInitialFocus();
        public IModalFocusNode? ContainerNode => Container;

        public IReadOnlyList<IModalFocusNode> GetFocusableNodes(bool submenuOnly)
        {
            if (submenuOnly)
                return Focusables.Where(f => f.IsInSubmenu).ToList();
            return Focusables;
        }

        public (bool Handled, bool DefaultPrevented, bool PropagationStopped) SendKey(
            string key,
            KeyModifiers modifiers = KeyModifiers.None,
            bool isComposing = false)
        {
            var handled = AwModalHost.TryHandleKeyForTest(
                key,
                modifiers,
                this,
                out var dp,
                out var sp,
                isComposing);
            return (handled, dp, sp);
        }
    }

    private static KeyEvent CreateRealKeyEvent(string key, KeyModifiers modifiers = KeyModifiers.None, PhysicalKey physicalKey = default)
    {
        var text = key == " " ? " " : (key.Length == 1 ? key : string.Empty);
        var raw = new RawKeyEvent(RawKeyEventType.Down, physicalKey, modifiers, false, 0, TimeSpan.Zero, text);

        foreach (var ctor in typeof(KeyEvent).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
        {
            var ps = ctor.GetParameters();
            var args = new object?[ps.Length];
            var ok = true;
            for (var i = 0; i < ps.Length; i++)
            {
                var p = ps[i];
                var pt = p.ParameterType;
                var name = (p.Name ?? string.Empty).ToLowerInvariant();
                if (pt == typeof(RawKeyEvent)) args[i] = raw;
                else if (pt == typeof(string))
                    args[i] = name.Contains("type") ? "keydown" : (name.Contains("text") ? text : key);
                else if (pt == typeof(PhysicalKey)) args[i] = physicalKey;
                else if (pt == typeof(KeyModifiers)) args[i] = modifiers;
                else if (pt == typeof(bool)) args[i] = false;
                else if (pt == typeof(int)) args[i] = 0;
                else if (pt == typeof(uint)) args[i] = 0u;
                else if (pt == typeof(long)) args[i] = 0L;
                else if (pt == typeof(TimeSpan)) args[i] = TimeSpan.Zero;
                else if (typeof(Element).IsAssignableFrom(pt) || !pt.IsValueType) args[i] = null;
                else { ok = false; break; }
            }
            if (!ok) continue;
            try
            {
                var instance = (KeyEvent)ctor.Invoke(args);
                if (string.Equals(instance.Key, key, StringComparison.Ordinal))
                    return instance;
            }
            catch { }
        }

        var fallback = (KeyEvent)RuntimeHelpers.GetUninitializedObject(typeof(KeyEvent));
        for (var t = typeof(KeyEvent); t != null; t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var fn = f.Name.ToLowerInvariant();
                if (f.FieldType == typeof(RawKeyEvent)) f.SetValue(fallback, raw);
                else if (f.FieldType == typeof(string) && fn.Contains("key")) f.SetValue(fallback, key);
                else if (f.FieldType == typeof(PhysicalKey)) f.SetValue(fallback, physicalKey);
                else if (f.FieldType == typeof(KeyModifiers)) f.SetValue(fallback, modifiers);
            }
        }
        return fallback;
    }

    // ── 1. No modal open: TryHandlePreviewKeyDown returns false without blocking ──

    [Fact]
    public void NoModalOpen_TryHandlePreviewKeyDown_ReturnsFalseWithoutBlocking()
    {
        Assert.False(AwModalHost.HasOpenModal);
        var ke = CreateRealKeyEvent("Escape");
        Assert.False(AwModalHost.TryHandlePreviewKeyDown(ke));
        Assert.False(ke.DefaultPrevented);
        Assert.False(ke.IsPropagationStopped);
    }

    // ── 2. ConfirmDialog: default focus on Confirm (incl. isDanger), Tab wrap, Enter on focused button, Escape cancel ──

    [Fact]
    public async Task ConfirmDialog_DefaultFocusIsConfirm_TabCycles_EnterActivatesFocusedButton_EscapeCancels()
    {
        var harness = new ModalFocusHarness();

        // Danger confirm still defaults focus to Confirm button
        var task1 = AwCoreDialogs.ConfirmAsync("删除分组", "确认删除？", "删除", "取消", isDanger: true);
        harness.Rebuild(applyInitialFocus: true);

        Assert.Equal("删除", harness.Focused?.Id);
        Assert.Equal(["取消", "删除"], harness.Focusables.Select(f => f.Id).ToArray());

        // Tab wraps: 删除 -> 取消 -> 删除
        var (hTab1, dp1, sp1) = harness.SendKey("Tab");
        Assert.True(hTab1 && dp1 && sp1);
        Assert.Equal("取消", harness.Focused?.Id);

        harness.SendKey("Tab");
        Assert.Equal("删除", harness.Focused?.Id);

        // Shift+Tab moves back to 取消; pressing Enter activates focused Cancel (false), NOT default Confirm!
        harness.SendKey("Tab", KeyModifiers.Shift);
        Assert.Equal("取消", harness.Focused?.Id);
        var (hEnterCancel, dpEnter, spEnter) = harness.SendKey("Enter");
        Assert.True(hEnterCancel && dpEnter && spEnter);
        Assert.False(await task1);
        Assert.False(AwModalHost.HasOpenModal);

        // Default Enter on initial focus (Confirm) resolves true
        var task2 = AwCoreDialogs.ConfirmAsync("确认操作", "继续吗？", "确定", "取消");
        harness.Rebuild(applyInitialFocus: true);
        Assert.Equal("确定", harness.Focused?.Id);
        harness.SendKey("Enter");
        Assert.True(await task2);
        Assert.False(AwModalHost.HasOpenModal);

        // Escape cancels (false)
        var task3 = AwCoreDialogs.ConfirmAsync("确认操作", "继续吗？", "确定", "取消");
        harness.Rebuild(applyInitialFocus: true);
        harness.SendKey("Escape");
        Assert.False(await task3);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task ConfirmDialog_Cancellation_ClosesModalAndReturnsFalse()
    {
        using var cts = new CancellationTokenSource();
        var task = AwCoreDialogs.ConfirmAsync(
            "确认操作",
            "继续吗？",
            "确定",
            "取消",
            ct: cts.Token);

        Assert.True(AwModalHost.HasOpenModal);
        cts.Cancel();
        Assert.False(await task);
        Assert.False(AwModalHost.HasOpenModal);

        var preCanceled = new CancellationToken(canceled: true);
        var preCanceledTask = AwCoreDialogs.ConfirmAsync(
            "确认操作",
            "继续吗？",
            "确定",
            "取消",
            ct: preCanceled);
        Assert.True(preCanceledTask.IsCompleted);
        Assert.False(await preCanceledTask);
        Assert.False(AwModalHost.HasOpenModal);
    }

    [Fact]
    public async Task NtfsPendingConfirm_OwnerDispose_CancelsDialogAndSkipsService()
    {
        var actions = new List<NtfsServiceActionKind>();
        var controller = new AwNtfsServiceActionsController(
            new NullServiceProvider(),
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ResolveBackendAsync = (_, _) => Task.FromResult<ActiveSearchBackendInfo?>(
                    new(
                        SearchBackendKind.BuiltInSqlite,
                        null,
                        null,
                        IsFallback: true,
                        FallbackReason: null,
                        NtfsState: NtfsServiceState.NotInstalled,
                        EverythingSupportsFolderSizes: false)),
                ExecuteActionAsync = (kind, _, _) =>
                {
                    actions.Add(kind);
                    return Task.FromResult(true);
                },
                ShowToast = (_, _) => { }
            });

        var promptTask = controller.MaybePromptEnableAsync(["C:\\Work"]);
        await WaitUntilAsync(() => AwModalHost.HasOpenModal);
        Assert.True(controller.IsBusy);

        controller.Dispose();
        Assert.False(await promptTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.False(controller.IsBusy);
        Assert.Empty(actions);
    }

    // ── 3. ConflictDialog: default focus on KeepBoth, Tab cycle, Space toggles ApplyAll, Enter defaults to KeepBoth ──

    [Fact]
    public async Task ConflictDialog_DefaultFocusIsKeepBoth_TabCycles_SpaceTogglesApplyAll_EnterDefaultsToKeepBoth()
    {
        var harness = new ModalFocusHarness();
        var task = AwCoreDialogs.ResolveConflictAsync(MakeConflict());
        harness.Rebuild(applyInitialFocus: true);

        Assert.Equal("keep-both", harness.Focused?.Id);
        Assert.Equal(
            ["conflict-apply-all", "cancel", "skip", "replace", "replace-menu-toggle", "keep-both"],
            harness.Focusables.Select(f => f.Id).ToArray());

        // Forward Tab wraps from last (keep-both) to first (conflict-apply-all)
        harness.SendKey("Tab");
        Assert.Equal("conflict-apply-all", harness.Focused?.Id);

        // Space toggles ApplyToRemaining checkbox without closing dialog
        var (hSpace, dpSpace, spSpace) = harness.SendKey(" ");
        Assert.True(hSpace && dpSpace && spSpace);
        Assert.True(AwModalHost.HasOpenModal);

        // Enter while on checkbox triggers default action: KeepBoth with ApplyToRemaining = true
        harness.SendKey("Enter");
        var decision = await task;
        Assert.Equal(FileConflictAction.KeepBoth, decision.Action);
        Assert.True(decision.ApplyToRemaining);
        Assert.False(AwModalHost.HasOpenModal);

        // Tabbing to Skip and pressing Enter chooses Skip (NOT KeepBoth)
        var task2 = AwCoreDialogs.ResolveConflictAsync(MakeConflict());
        harness.Rebuild(applyInitialFocus: true);
        harness.SendKey("Tab"); // apply-all
        harness.SendKey("Tab"); // cancel
        harness.SendKey("Tab"); // skip
        Assert.Equal("skip", harness.Focused?.Id);
        harness.SendKey("Enter");
        var decision2 = await task2;
        Assert.Equal(FileConflictAction.Skip, decision2.Action);
        Assert.False(decision2.ApplyToRemaining);
    }

    // ── 4. ConflictDialog: Escape closes Replace menu first, then cancels dialog ──

    [Fact]
    public async Task ConflictDialog_EscapeClosesReplaceMenuFirst_ThenCancelsDialog()
    {
        var harness = new ModalFocusHarness();
        var task = AwCoreDialogs.ResolveConflictAsync(MakeConflict());
        harness.Rebuild(applyInitialFocus: true);

        // Shift+Tab from keep-both lands on replace-menu-toggle
        harness.SendKey("Tab", KeyModifiers.Shift);
        Assert.Equal("replace-menu-toggle", harness.Focused?.Id);

        // Space opens Replace dropdown menu
        harness.SendKey("Space");
        harness.Rebuild(applyInitialFocus: false);

        // Verify dismiss backdrop has NO TabIndex>=0, while replace-older menuitem IS focusable
        var replaceOlderNode = Assert.Single(harness.Focusables, f => f.Id == "replace-older");
        Assert.True(replaceOlderNode.IsInSubmenu);
        Assert.DoesNotContain(harness.AllNodes, n =>
            n is Div d && d.Style.Text?.Contains("z-index:8600", StringComparison.Ordinal) == true && d.TabIndex >= 0);

        // First Escape closes menu ONLY — conflict dialog stays open!
        var (hEsc1, dpEsc1, spEsc1) = harness.SendKey("Escape");
        Assert.True(hEsc1 && dpEsc1 && spEsc1);
        Assert.True(AwModalHost.HasOpenModal);
        Assert.False(task.IsCompleted);

        harness.Rebuild(applyInitialFocus: false);
        Assert.DoesNotContain(harness.Focusables, f => f.Id == "replace-older");

        // Second Escape cancels the conflict dialog
        var (hEsc2, dpEsc2, spEsc2) = harness.SendKey("Escape");
        Assert.True(hEsc2 && dpEsc2 && spEsc2);
        Assert.False(AwModalHost.HasOpenModal);
        await Assert.ThrowsAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task ConflictDialog_DifferentTypes_DisablesReplaceOlder_AndBlocksKeepBothWhileMenuOpen()
    {
        var harness = new ModalFocusHarness();
        var task = AwCoreDialogs.ResolveConflictAsync(MakeConflict(srcDir: true, dstDir: false));
        harness.Rebuild(applyInitialFocus: true);

        // Open Replace menu via replace-menu-toggle
        harness.SendKey("Tab", KeyModifiers.Shift);
        Assert.Equal("replace-menu-toggle", harness.Focused?.Id);
        harness.SendKey("Space");
        harness.Rebuild(applyInitialFocus: false);

        // ReplaceOlder is disabled and NOT in Focusables
        Assert.DoesNotContain(harness.Focusables, f => f.Id == "replace-older");
        Assert.Contains(harness.AllNodes, n =>
            n.Attributes["data-action"] == "replace-older" && n.Attributes["aria-disabled"] == "true");

        // Pressing Enter when focus is on container while menu is open must NOT trigger KeepBoth
        harness.Focused = harness.Container;
        harness.SendKey("Enter");
        Assert.True(AwModalHost.HasOpenModal);
        Assert.False(task.IsCompleted);

        // Escape closes menu first, second Escape cancels
        harness.SendKey("Escape");
        Assert.True(AwModalHost.HasOpenModal);
        harness.SendKey("Escape");
        await Assert.ThrowsAsync<OperationCanceledException>(() => task);
    }

    // ── 5. Unfocused modal blocks key penetration to file list behind it ──

    [Fact]
    public async Task UnfocusedModal_BlocksKeyPenetrationToFileList_AndPullsFocusIntoModal()
    {
        var harness = new ModalFocusHarness();
        var task = AwCoreDialogs.ResolveConflictAsync(MakeConflict());
        harness.Rebuild(applyInitialFocus: false);

        // Simulate focus still on file list canvas behind modal
        harness.Focused = harness.OutsideFileList;
        Assert.False(harness.Focused.IsInsideModal);

        // Navigation, Delete, Space (QuickPreview), type-ahead, and Cmd shortcuts must be blocked & absorbed
        foreach (var (key, mods) in new (string, KeyModifiers)[]
        {
            ("ArrowDown", KeyModifiers.None),
            ("Delete", KeyModifiers.None),
            (" ", KeyModifiers.None),
            ("a", KeyModifiers.None),
            ("c", KeyModifiers.Meta),
            ("w", KeyModifiers.Meta)
        })
        {
            harness.Focused = harness.OutsideFileList;
            var (handled, dp, sp) = harness.SendKey(key, mods);
            Assert.True(handled);
            Assert.True(dp, $"Key '{key}' ({mods}) should PreventDefault when modal is unfocused.");
            Assert.True(sp, $"Key '{key}' ({mods}) should StopPropagation when modal is unfocused.");
            Assert.Equal("keep-both", harness.Focused?.Id);
        }

        // Pressing Enter while unfocused triggers conflict default (KeepBoth) and blocks file-list rename/open
        harness.Focused = harness.OutsideFileList;
        var (hEnter, dpEnter, spEnter) = harness.SendKey("Enter");
        Assert.True(hEnter && dpEnter && spEnter);
        var decision = await task;
        Assert.Equal(FileConflictAction.KeepBoth, decision.Action);
    }

    // ── 6. Text inputs & multiline CodeEditor inside modal remain unblocked while shell shortcuts stay blocked ──

    [Fact]
    public async Task TextInputInsideModal_AllowsTypingSpaceAndMultilineEnter_WhileBlockingShellShortcuts()
    {
        var harness = new ModalFocusHarness();
        var passTask = AwCoreDialogs.PromptPasswordAsync("解锁压缩包", "请输入密码");
        harness.Rebuild(applyInitialFocus: true);

        Assert.True(harness.Focused?.IsSingleLineTextInput);

        // Normal typing, Space, Backspace, arrows, Cmd+A must NOT be PreventDefault/StopPropagation,
        // while TryHandlePreviewKeyDown still returns true to block MainShellView file-list shortcuts.
        foreach (var (key, mods) in new (string, KeyModifiers)[]
        {
            ("a", KeyModifiers.None),
            (" ", KeyModifiers.None),
            ("Backspace", KeyModifiers.None),
            ("ArrowLeft", KeyModifiers.None),
            ("a", KeyModifiers.Meta)
        })
        {
            var (handled, dp, sp) = harness.SendKey(key, mods);
            Assert.True(handled);
            Assert.False(dp, $"Key '{key}' inside Input must not be PreventDefault.");
            Assert.False(sp, $"Key '{key}' inside Input must not be StopPropagation.");
        }

        // Enter on password Input submits once
        var (hSubmit, dpSubmit, spSubmit) = harness.SendKey("Enter");
        Assert.True(hSubmit && dpSubmit && spSubmit);
        Assert.Equal("", await passTask);
        Assert.False(AwModalHost.HasOpenModal);

        // Multiline CodeEditor in HomeScriptCommandsDialog must NOT intercept Enter (newline stays intact)
        AwCoreDialogs.ShowHomeScriptCommandsDialog([("Build", "echo hi", "play")], _ => { });
        harness.Rebuild(applyInitialFocus: true);
        var codeEditorNode = Assert.Single(harness.Focusables, f => f.IsMultilineTextInput);
        harness.Focused = codeEditorNode;

        var (hMlEnter, dpMlEnter, spMlEnter) = harness.SendKey("Enter");
        Assert.True(hMlEnter);
        Assert.False(dpMlEnter);
        Assert.False(spMlEnter);
        Assert.True(AwModalHost.HasOpenModal);

        // Escape still dismisses script commands dialog cleanly
        harness.SendKey("Escape");
        Assert.False(AwModalHost.HasOpenModal);
    }

    // ── 7. Nested modals & real public AwModalHost.TryHandlePreviewKeyDown(KeyEvent) contract ──

    [Fact]
    public void NestedModals_AndPublicTryHandlePreviewKeyDown_EnforceTopModalPriorityAndMenuFirstEscape()
    {
        var outerDismissed = false;
        var innerDismissed = false;
        var innerMenuOpen = true;
        var enterCount = 0;

        AwModalHost.Show(
            "外层弹窗",
            _ => new Div(),
            onDismiss: () => outerDismissed = true);

        AwModalHost.Show(
            "内层弹窗",
            _ => new Div(),
            onDismiss: () => innerDismissed = true,
            onEnterConfirm: () => enterCount++,
            onEscape: () =>
            {
                if (!innerMenuOpen) return false;
                innerMenuOpen = false;
                return true;
            });

        // Space while modal open is absorbed & prevented
        var spaceKe = CreateRealKeyEvent(" ", physicalKey: PhysicalKey.Space);
        Assert.True(AwModalHost.TryHandlePreviewKeyDown(spaceKe));
        Assert.True(spaceKe.DefaultPrevented);
        Assert.True(spaceKe.IsPropagationStopped);

        // Enter triggers top modal's default confirm
        var enterKe = CreateRealKeyEvent("Enter");
        Assert.True(AwModalHost.TryHandlePreviewKeyDown(enterKe));
        Assert.True(enterKe.DefaultPrevented);
        Assert.True(enterKe.IsPropagationStopped);
        Assert.Equal(1, enterCount);

        // 1st Escape closes inner menu first, keeping both modals open
        var esc1 = CreateRealKeyEvent("Escape");
        Assert.True(AwModalHost.TryHandlePreviewKeyDown(esc1));
        Assert.True(esc1.DefaultPrevented);
        Assert.True(esc1.IsPropagationStopped);
        Assert.False(innerMenuOpen);
        Assert.False(innerDismissed);
        Assert.False(outerDismissed);
        Assert.Equal(2, AwModalHost.Snapshot().Count);

        // 2nd Escape dismisses ONLY inner modal
        var esc2 = CreateRealKeyEvent("Escape");
        Assert.True(AwModalHost.TryHandlePreviewKeyDown(esc2));
        Assert.True(innerDismissed);
        Assert.False(outerDismissed);
        Assert.Single(AwModalHost.Snapshot());

        // 3rd Escape dismisses outer modal
        var esc3 = CreateRealKeyEvent("Escape");
        Assert.True(AwModalHost.TryHandlePreviewKeyDown(esc3));
        Assert.True(outerDismissed);
        Assert.False(AwModalHost.HasOpenModal);

        // Once closed, TryHandlePreviewKeyDown returns false again
        var escAfter = CreateRealKeyEvent("Escape");
        Assert.False(AwModalHost.TryHandlePreviewKeyDown(escAfter));
        Assert.False(escAfter.DefaultPrevented);
        Assert.False(escAfter.IsPropagationStopped);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate()) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
        Assert.True(predicate(), "Timed out waiting for modal state.");
    }

    private sealed class NullServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }
}
