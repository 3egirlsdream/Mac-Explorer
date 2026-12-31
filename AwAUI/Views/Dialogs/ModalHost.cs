using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Views.Dialogs;

internal enum ModalInteractiveKind
{
    Button,
    Checkbox,
    Toggle,
    MenuItem
}

internal readonly record struct ModalInteractiveBinding(
    Ref<Element> ElementRef,
    Action Activate,
    ModalInteractiveKind Kind,
    bool IsInitialFocus,
    bool IsPrimary);

internal interface IModalFocusNode
{
    bool IsFocusable { get; }
    bool IsFocused { get; }
    bool IsTextInput { get; }
    bool IsSingleLineTextInput { get; }
    bool IsMultilineTextInput { get; }
    bool IsInsideModal { get; }
    bool IsInteractive(out ModalInteractiveKind kind, out Action? activate);
    bool IsSameOrAncestorOf(IModalFocusNode? other);
    void Focus();
}

internal interface IModalFocusContext
{
    IModalFocusNode? FocusedNode { get; }
    IModalFocusNode? TargetNode { get; }
    IModalFocusNode? InitialFocusNode { get; }
    IModalFocusNode? ContainerNode { get; }
    IReadOnlyList<IModalFocusNode> GetFocusableNodes(bool submenuOnly);
}

internal sealed class ModalKeyboardScope
{
    public readonly Ref<Element> LayerRef = new();
    public readonly Ref<Element> CardRef = new();
    public Ref<Element>? SubmenuRootRef { get; set; }
    public Func<bool>? EscapeHandler { get; set; }
    public Func<bool>? IsSubmenuOpen { get; set; }
    public Func<Element?>? InitialFocusProvider { get; set; }

    private readonly List<ModalInteractiveBinding> _bindings = [];
    private Ref<Element>? _preferredInitialFocusRef;

    public void ClearBindings()
    {
        _bindings.Clear();
        _preferredInitialFocusRef = null;
    }

    public void SetPreferredInitialFocus(Ref<Element>? elementRef)
        => _preferredInitialFocusRef = elementRef;

    public void AddBinding(
        Ref<Element> elementRef,
        Action activate,
        ModalInteractiveKind kind,
        bool isInitialFocus = false,
        bool isPrimary = false)
    {
        for (var i = 0; i < _bindings.Count; i++)
        {
            if (ReferenceEquals(_bindings[i].ElementRef, elementRef))
            {
                _bindings[i] = new ModalInteractiveBinding(elementRef, activate, kind, isInitialFocus, isPrimary);
                return;
            }
        }
        _bindings.Add(new ModalInteractiveBinding(elementRef, activate, kind, isInitialFocus, isPrimary));
    }

    public bool IsSubmenuCurrentlyOpen() => IsSubmenuOpen?.Invoke() == true;

    public bool TryGetBinding(Element? el, out ModalInteractiveBinding binding)
    {
        var layer = LayerRef.Current;
        for (var cur = el; cur != null; cur = cur.Parent)
        {
            for (var i = 0; i < _bindings.Count; i++)
            {
                var candidate = _bindings[i];
                if (ReferenceEquals(candidate.ElementRef.Current, cur))
                {
                    binding = candidate;
                    return true;
                }
            }
            if (layer != null && ReferenceEquals(cur, layer))
                break;
        }
        binding = default;
        return false;
    }

    public Element? ResolveInitialFocusElement()
    {
        if (InitialFocusProvider?.Invoke() is { IsFocusable: true } explicitEl)
            return explicitEl;

        if (_preferredInitialFocusRef?.Current is { IsFocusable: true } prefEl)
            return prefEl;

        for (var i = 0; i < _bindings.Count; i++)
        {
            if (_bindings[i].IsInitialFocus && _bindings[i].ElementRef.Current is { IsFocusable: true } marked)
                return marked;
        }

        var root = CardRef.Current ?? LayerRef.Current;
        if (root != null)
        {
            var firstInput = FindFirstFocusableInput(root);
            if (firstInput != null)
                return firstInput;
        }

        for (var i = 0; i < _bindings.Count; i++)
        {
            if (_bindings[i].IsPrimary && _bindings[i].ElementRef.Current is { IsFocusable: true } primary)
                return primary;
        }

        if (root != null)
        {
            var focusables = new List<Element>();
            CollectFocusableElements(root, root, focusables);
            if (focusables.Count > 0)
                return focusables[0];
        }

        return CardRef.Current ?? LayerRef.Current;
    }

    internal static Element? FindFirstFocusableInput(Element el)
    {
        if (el is InputElement && el.IsFocusable)
            return el;
        foreach (var child in el.Children)
        {
            if (FindFirstFocusableInput(child) is { } found)
                return found;
        }
        return null;
    }

    internal static void CollectFocusableElements(Element current, Element? excludeSelf, List<Element> results)
    {
        if (!ReferenceEquals(current, excludeSelf) && current.IsFocusable)
            results.Add(current);

        foreach (var child in current.Children)
            CollectFocusableElements(child, excludeSelf, results);
    }
}

public sealed class AwModalEntry
{
    public long Id { get; init; }
    public required string Title { get; init; }
    public string? Subtitle { get; init; }
    public int Width { get; init; } = 440;
    public int? MaxHeight { get; init; } = 680;
    public int? FixedHeight { get; init; }
    public bool ScrollBody { get; init; } = true;
    public required Func<Action, Node> ContentFactory { get; init; }
    public Action? OnDismiss { get; init; }
    public Action? OnEnterConfirm { get; init; }
    public Func<bool>? OnEscape { get; init; }

    internal ModalKeyboardScope KeyboardScope { get; } = new();

    internal bool TryHandleEscape()
    {
        if (OnEscape?.Invoke() == true)
            return true;
        if (KeyboardScope.EscapeHandler?.Invoke() == true)
            return true;
        return false;
    }
}

/// <summary>
/// Central modal dialog host rendered inside MainShellView with backdrop dim,
/// transparent titlebar + 1px DialogDividerBrush divider, Escape to dismiss, and async result support.
/// </summary>
public static class AwModalHost
{
    private static readonly object Gate = new();
    private static readonly List<AwModalEntry> Stack = [];
    private static long _nextId;
    private static KeyEvent? _lastPreviewEvent;

    public static event Action? Changed;

    public static IReadOnlyList<AwModalEntry> Snapshot()
    {
        lock (Gate) return [.. Stack];
    }

    public static bool HasOpenModal
    {
        get { lock (Gate) return Stack.Count > 0; }
    }

    internal static AwModalEntry? GetTopEntry()
    {
        lock (Gate) return Stack.Count > 0 ? Stack[^1] : null;
    }

    internal static ModalKeyboardScope? GetScope(long id)
    {
        lock (Gate)
        {
            for (var i = Stack.Count - 1; i >= 0; i--)
            {
                if (Stack[i].Id == id)
                    return Stack[i].KeyboardScope;
            }
            return null;
        }
    }

    internal static ModalKeyboardScope? TryResolveScopeForComponent(global::AwAUI.UI.Component component)
    {
        AwModalEntry[] entries;
        lock (Gate)
        {
            if (Stack.Count == 0) return null;
            entries = [.. Stack];
        }

        if (component.IsMounted)
        {
            foreach (var rootEl in component.GetRootElements())
            {
                for (var i = entries.Length - 1; i >= 0; i--)
                {
                    if (IsElementInsideModal(entries[i], rootEl))
                        return entries[i].KeyboardScope;
                }
            }
        }

        return entries[^1].KeyboardScope;
    }

    public static long Show(
        string title,
        Func<Action, Node> contentFactory,
        int width = 440,
        int? maxHeight = 680,
        string? subtitle = null,
        Action? onDismiss = null,
        Action? onEnterConfirm = null,
        int? fixedHeight = null,
        bool scrollBody = true,
        Func<bool>? onEscape = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var entry = new AwModalEntry
        {
            Id = id,
            Title = title,
            Subtitle = subtitle,
            Width = width,
            MaxHeight = maxHeight,
            FixedHeight = fixedHeight,
            ScrollBody = scrollBody,
            ContentFactory = contentFactory,
            OnDismiss = onDismiss,
            OnEnterConfirm = onEnterConfirm,
            OnEscape = onEscape
        };
        lock (Gate) Stack.Add(entry);
        NotifyChanged();
        return id;
    }

    public static Task<T?> ShowAsync<T>(
        string title,
        Func<Action<T?>, Node> contentFactory,
        int width = 440,
        int? maxHeight = 680,
        string? subtitle = null,
        int? fixedHeight = null,
        bool scrollBody = true)
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id = 0;
        void Finish(T? value)
        {
            if (tcs.TrySetResult(value))
                Close(id);
        }
        id = Show(
            title,
            _ => contentFactory(Finish),
            width,
            maxHeight,
            subtitle,
            onDismiss: () => tcs.TrySetResult(default),
            fixedHeight: fixedHeight,
            scrollBody: scrollBody);
        return tcs.Task;
    }

    public static void Close(long id)
    {
        AwModalEntry? removed = null;
        lock (Gate)
        {
            var idx = Stack.FindIndex(e => e.Id == id);
            if (idx >= 0)
            {
                removed = Stack[idx];
                Stack.RemoveAt(idx);
            }
        }
        if (removed != null)
            NotifyChanged();
    }

    public static void DismissTop()
    {
        AwModalEntry? top = null;
        lock (Gate)
        {
            if (Stack.Count > 0)
            {
                top = Stack[^1];
                Stack.RemoveAt(Stack.Count - 1);
            }
        }
        if (top != null)
        {
            top.OnDismiss?.Invoke();
            NotifyChanged();
        }
    }

    public static void CloseAll()
    {
        List<AwModalEntry> copy;
        lock (Gate)
        {
            copy = [.. Stack];
            Stack.Clear();
            _lastPreviewEvent = null;
        }
        foreach (var e in copy) e.OnDismiss?.Invoke();
        if (copy.Count > 0)
            NotifyChanged();
    }

    /// <summary>
    /// Root preview key interceptor invoked at the top of MainShellView.OnRootPreviewKeyDown.
    /// Returns true whenever a modal is open so shell/file-list shortcuts never fire behind it,
    /// while preserving legitimate text editing and button/control activation inside the modal.
    /// </summary>
    public static bool TryHandlePreviewKeyDown(KeyEvent ke)
    {
        var top = GetTopEntry();
        if (top == null) return false;
        if (ke == null) return true;

        _lastPreviewEvent = ke;

        var focusContext = new LiveModalFocusContext(top, ke);
        return HandleKeyCore(
            top,
            NormalizeKey(ke),
            ke.Modifiers,
            ke.IsComposing,
            ke.DefaultPrevented,
            ke.IsPropagationStopped,
            focusContext,
            ke.PreventDefault,
            ke.StopPropagation);
    }

    internal static bool TryHandleOverlayBubbleKeyDown(KeyEvent ke)
    {
        if (ke == null || ReferenceEquals(_lastPreviewEvent, ke))
            return false;
        return TryHandlePreviewKeyDown(ke);
    }

    internal static bool TryHandleKeyForTest(
        string key,
        KeyModifiers modifiers,
        IModalFocusContext focusContext,
        out bool defaultPrevented,
        out bool propagationStopped,
        bool isComposing = false)
    {
        defaultPrevented = false;
        propagationStopped = false;
        var top = GetTopEntry();
        if (top == null) return false;

        var dp = false;
        var sp = false;
        var result = HandleKeyCore(
            top,
            NormalizeKeyName(key, default),
            modifiers,
            isComposing,
            defaultPrevented: false,
            propagationStopped: false,
            focusContext,
            preventDefault: () => dp = true,
            stopPropagation: () => sp = true);
        defaultPrevented = dp;
        propagationStopped = sp;
        return result;
    }

    private static bool HandleKeyCore(
        AwModalEntry top,
        string normalizedKey,
        KeyModifiers modifiers,
        bool isComposing,
        bool defaultPrevented,
        bool propagationStopped,
        IModalFocusContext focusContext,
        Action preventDefault,
        Action stopPropagation)
    {
        var focused = focusContext.FocusedNode;
        var target = focusContext.TargetNode;
        var activeNode = focused?.IsInsideModal == true
            ? focused
            : (target?.IsInsideModal == true ? target : null);
        var insideModal = activeNode != null;

        if (isComposing)
        {
            if (!insideModal)
            {
                preventDefault();
                stopPropagation();
            }
            return true;
        }

        if (defaultPrevented || propagationStopped)
            return true;

        var noMods = modifiers == KeyModifiers.None;

        // 1. Escape: close open inner menu/dropdown first, otherwise dismiss top modal.
        if (normalizedKey == "Escape" && noMods)
        {
            preventDefault();
            stopPropagation();
            if (top.TryHandleEscape())
                return true;
            DismissTop();
            return true;
        }

        // 2. Tab / Shift+Tab: strict focus trap cycling inside top modal (or its open submenu).
        if (normalizedKey == "Tab" && (modifiers == KeyModifiers.None || modifiers == KeyModifiers.Shift))
        {
            preventDefault();
            stopPropagation();
            CycleFocus(top, focusContext, backwards: modifiers.HasFlag(KeyModifiers.Shift));
            return true;
        }

        // 3. Space: keep typing inside text inputs; activate focused button/checkbox/toggle/menuitem; block leak.
        if (normalizedKey == "Space" && noMods)
        {
            if (activeNode is { IsTextInput: true })
                return true;

            if (activeNode != null && activeNode.IsInteractive(out _, out var activateSpace) && activateSpace != null)
            {
                preventDefault();
                stopPropagation();
                activateSpace();
                return true;
            }

            preventDefault();
            stopPropagation();
            if (!insideModal)
                FocusDefaultNode(focusContext);
            return true;
        }

        // 4. Enter: allow multiline editor newline; activate focused button/menuitem; or run default confirm.
        if (normalizedKey == "Enter" && noMods)
        {
            if (activeNode is { IsMultilineTextInput: true })
                return true;

            if (activeNode != null
                && activeNode.IsInteractive(out var kind, out var activateEnter)
                && activateEnter != null
                && kind is ModalInteractiveKind.Button or ModalInteractiveKind.MenuItem)
            {
                preventDefault();
                stopPropagation();
                activateEnter();
                return true;
            }

            if (activeNode is { IsSingleLineTextInput: true })
            {
                if (top.OnEnterConfirm != null && !top.KeyboardScope.IsSubmenuCurrentlyOpen())
                {
                    preventDefault();
                    stopPropagation();
                    top.OnEnterConfirm.Invoke();
                }
                return true;
            }

            if (top.OnEnterConfirm != null && !top.KeyboardScope.IsSubmenuCurrentlyOpen())
            {
                preventDefault();
                stopPropagation();
                top.OnEnterConfirm.Invoke();
                return true;
            }

            if (!insideModal)
            {
                preventDefault();
                stopPropagation();
                FocusDefaultNode(focusContext);
            }
            return true;
        }

        // 5. All other keys:
        // Inside modal -> allow normal text editing / local control navigation, while returning true blocks shell shortcuts.
        // Outside modal (unfocused) -> preventDefault + stopPropagation so nothing penetrates to the file list behind it.
        if (!insideModal)
        {
            preventDefault();
            stopPropagation();
            FocusDefaultNode(focusContext);
        }
        return true;
    }

    private static void CycleFocus(AwModalEntry top, IModalFocusContext context, bool backwards)
    {
        var submenuOnly = top.KeyboardScope.IsSubmenuCurrentlyOpen();
        var focusables = context.GetFocusableNodes(submenuOnly);
        if (focusables.Count == 0 && submenuOnly)
            focusables = context.GetFocusableNodes(submenuOnly: false);

        if (focusables.Count == 0)
        {
            context.ContainerNode?.Focus();
            return;
        }

        var current = context.FocusedNode;
        var currentIdx = -1;
        if (current != null)
        {
            for (var i = 0; i < focusables.Count; i++)
            {
                if (focusables[i].IsSameOrAncestorOf(current) || focusables[i].IsFocused)
                {
                    currentIdx = i;
                    break;
                }
            }
        }

        int nextIdx;
        if (backwards)
            nextIdx = currentIdx < 0 ? focusables.Count - 1 : (currentIdx - 1 + focusables.Count) % focusables.Count;
        else
            nextIdx = currentIdx < 0 ? 0 : (currentIdx + 1) % focusables.Count;

        focusables[nextIdx].Focus();
    }

    private static void FocusDefaultNode(IModalFocusContext context)
    {
        var target = context.InitialFocusNode ?? context.ContainerNode;
        target?.Focus();
    }

    internal static bool FocusTopModalNow(long expectedId)
    {
        var top = GetTopEntry();
        if (top == null || top.Id != expectedId)
            return false;

        var target = top.KeyboardScope.ResolveInitialFocusElement();
        if (target == null)
            return false;

        if (!target.IsFocused)
            target.Focus();
        return target.IsFocused || target.IsFocusable;
    }

    internal static bool IsElementInsideModal(AwModalEntry entry, Element? el)
    {
        if (el == null) return false;
        var layer = entry.KeyboardScope.LayerRef.Current;
        var card = entry.KeyboardScope.CardRef.Current;
        if (layer == null && card == null) return false;

        for (var cur = el; cur != null; cur = cur.Parent)
        {
            if ((layer != null && ReferenceEquals(cur, layer))
                || (card != null && ReferenceEquals(cur, card)))
                return true;
        }
        return false;
    }

    internal static void RegisterComponentContent(
        global::AwAUI.UI.Component component,
        Node rootNode,
        ModalKeyboardScope? explicitScope = null,
        Ref<Element>? initialFocusRef = null)
    {
        var scope = explicitScope ?? TryResolveScopeForComponent(component);
        if (scope == null)
        {
            EnhanceModalNode(scope: null, rootNode);
            return;
        }
        scope.ClearBindings();
        if (initialFocusRef != null)
            scope.SetPreferredInitialFocus(initialFocusRef);
        EnhanceModalNode(scope, rootNode);
    }

    internal static void EnhanceModalNode(ModalKeyboardScope? scope, Node? node)
    {
        if (node == null || node is global::AwAUI.UI.Component)
            return;

        if (node is Div div)
        {
            var cls = div.Class.Text ?? string.Empty;
            var isDisabled = HasCssToken(cls, "disabled")
                || string.Equals(div.Attributes["aria-disabled"], "true", StringComparison.OrdinalIgnoreCase);

            var isButton = HasCssToken(cls, "btn") || HasCssToken(cls, "segment-btn");
            var isToggle = HasCssToken(cls, "toggle-switch");
            var isExplicitModalControl = string.Equals(
                div.Attributes["data-modal-activate"], "true", StringComparison.OrdinalIgnoreCase);

            if (!isDisabled && div.OnClick != null && (isButton || isToggle || isExplicitModalControl))
            {
                div.TabIndex = 0;
                if (string.IsNullOrEmpty(div.Attributes["role"]))
                    div.Attributes["role"] = isToggle ? "switch" : "button";

                var click = div.OnClick;
                var kind = isToggle ? ModalInteractiveKind.Toggle : ModalInteractiveKind.Button;
                var isAutoFocus = string.Equals(div.Attributes["data-autofocus"], "true", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(div.Attributes["data-default"], "true", StringComparison.OrdinalIgnoreCase);
                var isPrimary = isButton && HasCssToken(cls, "primary");

                var elRef = div.Ref ?? (div.Ref = new Ref<Element>());
                void Activate() => InvokeClickSafely(click);

                scope?.AddBinding(elRef, Activate, kind, isInitialFocus: isAutoFocus, isPrimary: isPrimary);

                if (div.OnKeyDown == null)
                {
                    div.OnKeyDown = ke =>
                    {
                        if (ke == null || ke.DefaultPrevented || ke.IsPropagationStopped) return;
                        if (ke.Modifiers != KeyModifiers.None) return;
                        if (FileDragService.IsSpaceKey(ke) || (kind == ModalInteractiveKind.Button && IsEnterKey(ke)))
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            Activate();
                        }
                    };
                }
            }
        }

        if (node is ElementNode en)
        {
            foreach (var child in en.Children)
                EnhanceModalNode(scope, child);
        }
    }

    private static void InvokeClickSafely(Action<PointerEvent> handler)
    {
        try
        {
            handler(null!);
        }
        catch (NullReferenceException)
        {
            // Ignore PointerEvent dereference when activated synthetically without pointer context.
        }
    }

    private static bool HasCssToken(string classText, string token)
    {
        if (string.IsNullOrEmpty(classText)) return false;
        var start = 0;
        while (start < classText.Length)
        {
            while (start < classText.Length && char.IsWhiteSpace(classText[start])) start++;
            if (start >= classText.Length) break;
            var end = start;
            while (end < classText.Length && !char.IsWhiteSpace(classText[end])) end++;
            if (end - start == token.Length && string.Compare(classText, start, token, 0, token.Length, StringComparison.Ordinal) == 0)
                return true;
            start = end;
        }
        return false;
    }

    private static string NormalizeKey(KeyEvent ke)
        => NormalizeKeyName(ke.Key, ke.PhysicalKey);

    private static string NormalizeKeyName(string? rawKey, PhysicalKey physicalKey)
    {
        if (rawKey is " " or "Space" or "Spacebar" || physicalKey == PhysicalKey.Space)
            return "Space";
        if (string.IsNullOrEmpty(rawKey))
            return string.Empty;
        if (string.Equals(rawKey, "Escape", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawKey, "Esc", StringComparison.OrdinalIgnoreCase))
            return "Escape";
        if (string.Equals(rawKey, "Enter", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawKey, "Return", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rawKey, "NumpadEnter", StringComparison.OrdinalIgnoreCase))
            return "Enter";
        if (string.Equals(rawKey, "Tab", StringComparison.OrdinalIgnoreCase))
            return "Tab";
        return rawKey;
    }

    private static bool IsEnterKey(KeyEvent ke)
        => NormalizeKey(ke) == "Enter";

    private static bool IsMultilineTextInput(Element? el)
    {
        for (var cur = el; cur != null; cur = cur.Parent)
        {
            if (cur.CustomTextInputClient != null)
                return true;
            if (string.Equals(cur.Tag, "textarea", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsSingleLineTextInput(Element? el)
    {
        if (el == null || IsMultilineTextInput(el)) return false;
        return ShortcutDispatcher.IsTextInputElement(el);
    }

    private static void NotifyChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            Changed?.Invoke();
        else
            Dispatcher.UIThread.Post(() => Changed?.Invoke());
    }

    private sealed class LiveModalFocusNode : IModalFocusNode
    {
        private readonly AwModalEntry _entry;
        public Element Element { get; }

        public LiveModalFocusNode(AwModalEntry entry, Element element)
        {
            _entry = entry;
            Element = element;
        }

        public bool IsFocusable => Element.IsFocusable;
        public bool IsFocused => Element.IsFocused;
        public bool IsMultilineTextInput => AwModalHost.IsMultilineTextInput(Element);
        public bool IsSingleLineTextInput => AwModalHost.IsSingleLineTextInput(Element);
        public bool IsTextInput => ShortcutDispatcher.IsTextInputElement(Element);
        public bool IsInsideModal => IsElementInsideModal(_entry, Element);

        public bool IsInteractive(out ModalInteractiveKind kind, out Action? activate)
        {
            if (_entry.KeyboardScope.TryGetBinding(Element, out var binding))
            {
                kind = binding.Kind;
                activate = binding.Activate;
                return true;
            }
            kind = default;
            activate = null;
            return false;
        }

        public bool IsSameOrAncestorOf(IModalFocusNode? other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is not LiveModalFocusNode liveOther) return false;
            for (var cur = liveOther.Element; cur != null; cur = cur.Parent)
            {
                if (ReferenceEquals(cur, Element))
                    return true;
            }
            return false;
        }

        public void Focus() => Element.Focus();
    }

    private sealed class LiveModalFocusContext : IModalFocusContext
    {
        private readonly AwModalEntry _entry;
        private readonly Element? _focused;
        private readonly Element? _target;

        public LiveModalFocusContext(AwModalEntry entry, KeyEvent ke)
        {
            _entry = entry;
            var root = entry.KeyboardScope.LayerRef.Current?.Root
                ?? entry.KeyboardScope.CardRef.Current?.Root
                ?? ke.Target?.Root;
            _focused = root?.FocusManager.FocusedElement;
            _target = ke.Target;
        }

        public IModalFocusNode? FocusedNode => _focused != null ? new LiveModalFocusNode(_entry, _focused) : null;
        public IModalFocusNode? TargetNode => _target != null ? new LiveModalFocusNode(_entry, _target) : null;

        public IModalFocusNode? InitialFocusNode
        {
            get
            {
                var el = _entry.KeyboardScope.ResolveInitialFocusElement();
                return el != null ? new LiveModalFocusNode(_entry, el) : null;
            }
        }

        public IModalFocusNode? ContainerNode
        {
            get
            {
                var el = _entry.KeyboardScope.CardRef.Current ?? _entry.KeyboardScope.LayerRef.Current;
                return el != null ? new LiveModalFocusNode(_entry, el) : null;
            }
        }

        public IReadOnlyList<IModalFocusNode> GetFocusableNodes(bool submenuOnly)
        {
            Element? searchRoot;
            Element? excludeSelf;
            if (submenuOnly && _entry.KeyboardScope.SubmenuRootRef?.Current is { } subRoot)
            {
                searchRoot = subRoot;
                excludeSelf = subRoot;
            }
            else
            {
                searchRoot = _entry.KeyboardScope.CardRef.Current ?? _entry.KeyboardScope.LayerRef.Current;
                excludeSelf = searchRoot;
            }

            if (searchRoot == null) return [];

            var elements = new List<Element>();
            ModalKeyboardScope.CollectFocusableElements(searchRoot, excludeSelf, elements);
            if (elements.Count == 0) return [];

            var result = new List<IModalFocusNode>(elements.Count);
            for (var i = 0; i < elements.Count; i++)
                result.Add(new LiveModalFocusNode(_entry, elements[i]));
            return result;
        }
    }
}

/// <summary>
/// Renders the active modal stack on top of MainShellView with compact macOS dialog chrome.
/// </summary>
public sealed class AwModalOverlay : global::AwAUI.UI.Component
{
    private static ImageSource? _closeGlyphSource;
    private static ImageSource CloseGlyphSource => _closeGlyphSource ??= ImageSource.FromSvg(
        global::AwAUI.Svg.SvgDocument.Parse(
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"12\" height=\"12\" viewBox=\"0 0 12 12\">" +
            "<path d=\"M3.75,3.75 L8.25,8.25 M8.25,3.75 L3.75,8.25\" stroke=\"#760E08\" stroke-width=\"1.25\" stroke-linecap=\"round\" fill=\"none\"/>" +
            "</svg>"));

    private readonly Action _handler;
    private readonly Action<bool> _themeHandler;
    private bool _closeHovered;
    private bool _closePressed;
    private long _lastFocusedModalId;
    private Element? _restoreFocusElement;

    public AwModalOverlay()
    {
        _handler = () =>
        {
            if (IsMounted) Invalidate();
        };
        _themeHandler = _ =>
        {
            if (IsMounted) Invalidate();
        };
    }

    protected override void OnMount()
    {
        base.OnMount();
        AwModalHost.Changed += _handler;
        ThemeStylesheet.Changed += _themeHandler;
    }

    protected override void OnUnmount()
    {
        AwModalHost.Changed -= _handler;
        ThemeStylesheet.Changed -= _themeHandler;
        _lastFocusedModalId = 0;
        _restoreFocusElement = null;
        base.OnUnmount();
    }

    private void ScheduleInitialFocus(long modalId, int attempt = 0)
    {
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            var top = AwModalHost.GetTopEntry();
            if (top == null || top.Id != modalId) return;

            var target = top.KeyboardScope.ResolveInitialFocusElement();
            if (target != null)
            {
                if (!target.IsFocused)
                    target.Focus();
                if (target.IsFocused)
                    return;
            }

            if (attempt < 4)
                ScheduleInitialFocus(modalId, attempt + 1);
        }, priority);
    }

    private void ScheduleRestoreFocus(Element? target)
    {
        if (target == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || AwModalHost.HasOpenModal) return;
            if (target.Root != null && target.IsFocusable)
                target.Focus();
        }, DispatcherPriority.Loaded);
    }

    protected override Node Build()
    {
        var items = AwModalHost.Snapshot();
        if (items.Count == 0)
        {
            if (_lastFocusedModalId != 0)
            {
                _lastFocusedModalId = 0;
                var restore = _restoreFocusElement;
                _restoreFocusElement = null;
                ScheduleRestoreFocus(restore);
            }
            return new Div { Style = "display:none;" };
        }

        var top = items[^1];
        var scope = top.KeyboardScope;
        if (_lastFocusedModalId != top.Id)
        {
            if (_lastFocusedModalId == 0)
            {
                var prev = Root?.FocusManager.FocusedElement;
                if (prev != null && !AwModalHost.IsElementInsideModal(top, prev))
                    _restoreFocusElement = prev;
            }
            _lastFocusedModalId = top.Id;
            if (IsMounted)
                ScheduleInitialFocus(top.Id);
        }

        var dark = ThemeStylesheet.IsDark;
        var isMac = OperatingSystem.IsMacOS();
        var backdropBg = dark ? "rgba(0,0,0,0.46)" : "rgba(0,0,0,0.22)";
        var layer = new Div
        {
            Ref = scope.LayerRef,
            Style = $"position:fixed;inset:0;z-index:8500;display:flex;align-items:center;justify-content:center;background:{backdropBg};animation:aw-fade-in 140ms ease both;",
            OnClick = _ => AwModalHost.DismissTop(),
            OnKeyDown = ke => AwModalHost.TryHandleOverlayBubbleKeyDown(ke)
        };

        var heightCss = top.FixedHeight.HasValue
            ? $"height:min({top.FixedHeight.Value}px, 88vh);max-height:88vh;"
            : (top.MaxHeight.HasValue ? $"max-height:min({top.MaxHeight.Value}px, 88vh);" : "max-height:88vh;");

        // Outer host renders cleared-interior 8-slice WindowShadow so zero dark pixels bleed behind corners
        var shadowWrap = new Div
        {
            Style = $"position:relative;width:min({top.Width}px, 92vw);{heightCss}display:flex;flex-direction:column;border-radius:14px;background:transparent;box-shadow:none;overflow:visible;animation:aw-slide-up 180ms cubic-bezier(0.22, 1, 0.36, 1) both;",
            OnClick = e => e.StopPropagation()
        };

        // Inner clip card clips content to 14px corners with subtle 0.5px WindowBorder outline
        var card = new Div
        {
            Ref = scope.CardRef,
            TabIndex = 0,
            Style = $"position:relative;z-index:1;width:100%;{heightCss}display:flex;flex-direction:column;border-radius:14px;background:var(--dialog-content-bg);border:0.5px solid var(--window-border);overflow:hidden;box-sizing:border-box;outline:none;"
        };
        card.Attributes["role"] = "dialog";
        card.Attributes["aria-modal"] = "true";
        if (!string.IsNullOrWhiteSpace(top.Title))
            card.Attributes["aria-label"] = top.Title;

        // Compact macOS transparent titlebar matching WindowTitleBar 1:1
        var hasTitle = !string.IsNullOrWhiteSpace(top.Title);
        var divider = hasTitle ? "border-bottom:1px solid var(--dialog-divider);" : "";
        var titlePad = isMac ? "0 76px" : "0 44px";
        var titleBar = new Div
        {
            Style = $"position:relative;height:40px;min-height:40px;display:flex;flex-direction:row;align-items:center;justify-content:center;padding:{titlePad};background:transparent;flex-shrink:0;{divider}"
        };
        if (hasTitle)
        {
            var titleCenter = new Div { Style = "display:flex;flex-direction:row;align-items:baseline;justify-content:center;gap:8px;min-width:0;max-width:100%;" };
            titleCenter.Children.Add(new Span(top.Title) { Style = "font-size:13px;font-weight:600;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            if (!string.IsNullOrEmpty(top.Subtitle))
                titleCenter.Children.Add(new Span(top.Subtitle) { Style = "font-size:11.5px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            titleBar.Children.Add(titleCenter);
        }

        if (isMac)
        {
            var outlineColor = dark ? "rgba(0,0,0,0.188)" : "rgba(0,0,0,0.141)";
            var inactiveFill = dark ? "#555555" : "#C8C8C8";
            var closeFill = _closePressed ? "#E04A43" : "#FF5F57";

            var lights = new Div
            {
                Style = "position:absolute;left:14px;top:0;bottom:0;display:flex;flex-direction:row;align-items:center;gap:8px;"
            };

            var closeDot = new Div
            {
                Style = $"width:12px;height:12px;min-width:12px;min-height:12px;border-radius:999px;background:{closeFill};border:0.5px solid {outlineColor};box-sizing:border-box;display:flex;align-items:center;justify-content:center;cursor:default;flex-shrink:0;",
                OnPointerEnter = _ => { if (!_closeHovered) { _closeHovered = true; Invalidate(); } },
                OnPointerLeave = _ => { if (_closeHovered || _closePressed) { _closeHovered = false; _closePressed = false; Invalidate(); } },
                OnPointerDown = e => { e.StopPropagation(); _closePressed = true; Invalidate(); },
                OnPointerUp = _ => { if (_closePressed) { _closePressed = false; Invalidate(); } },
                OnClick = e => { e.StopPropagation(); AwModalHost.DismissTop(); }
            };
            closeDot.Attributes["title"] = "关闭 (Esc)";
            if (_closeHovered)
                closeDot.Children.Add(new Image { Source = CloseGlyphSource, Width = 12, Height = 12, Style = "width:12px;height:12px;pointer-events:none;" });
            lights.Children.Add(closeDot);

            // Disabled yellow minimize & green zoom dots matching macOS dialog chrome
            lights.Children.Add(new Div
            {
                Style = $"width:12px;height:12px;min-width:12px;min-height:12px;border-radius:999px;background:{inactiveFill};border:0.5px solid {outlineColor};box-sizing:border-box;flex-shrink:0;"
            });
            lights.Children.Add(new Div
            {
                Style = $"width:12px;height:12px;min-width:12px;min-height:12px;border-radius:999px;background:{inactiveFill};border:0.5px solid {outlineColor};box-sizing:border-box;flex-shrink:0;"
            });

            titleBar.Children.Add(lights);
        }
        else
        {
            var closeBtn = GlobalControls.Button(null, AwModalHost.DismissTop, "ghost", iconPath: ExtraIcons.Dismiss, iconSize: 12, title: "关闭 (Esc)", isIconOnly: true);
            var currentCloseStyle = closeBtn.Style.Text;
            closeBtn.Style = string.IsNullOrEmpty(currentCloseStyle)
                ? "position:absolute;right:8px;top:8px;width:24px;height:24px;min-width:24px;min-height:24px;border-radius:6px;padding:0;"
                : $"{currentCloseStyle.TrimEnd(';')};position:absolute;right:8px;top:8px;width:24px;height:24px;min-width:24px;min-height:24px;border-radius:6px;padding:0;";
            titleBar.Children.Add(closeBtn);
        }
        card.Children.Add(titleBar);

        var contentNode = top.ContentFactory(() => AwModalHost.Close(top.Id));
        if (contentNode is not global::AwAUI.UI.Component)
        {
            scope.ClearBindings();
            AwModalHost.EnhanceModalNode(scope, contentNode);
        }

        if (top.ScrollBody)
        {
            var body = new Div
            {
                Style = "flex:1;min-height:0;overflow:auto;display:flex;flex-direction:column;"
            };
            body.Children.Add(contentNode);
            card.Children.Add(AppScrollArea.Wrap(body, key: $"modal-body-scroll:{top.Id}"));
        }
        else
        {
            var body = new Div
            {
                Style = "flex:1;min-height:0;min-width:0;overflow:hidden;display:flex;flex-direction:column;"
            };
            body.Children.Add(contentNode);
            card.Children.Add(body);
        }

        shadowWrap.Children.Add(card);
        shadowWrap.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.Window, 14f, zIndex: 2));
        layer.Children.Add(shadowWrap);
        return layer;
    }
}
