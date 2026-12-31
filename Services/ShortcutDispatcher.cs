using System;
using System.Collections.Generic;
using Avalonia.Input;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using AwElement = global::AwAUI.UI.Element;
using AwInput = global::AwAUI.UI.Input;
using AwInputElement = global::AwAUI.UI.InputElement;
using AwKeyEvent = global::AwAUI.UI.KeyEvent;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AwRole = global::AwAUI.UI.Role;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Callbacks invoked by <see cref="ShortcutDispatcher"/> when a keyboard shortcut or Escape layer matches.
/// </summary>
public sealed class ShortcutCallbacks
{
    // Search & Tabs
    public Action? PageSearch { get; set; }
    public Action? GlobalSearch { get; set; }
    public Action? GitWorkspace { get; set; }
    public Action? NewTab { get; set; }
    public Action? CloseTab { get; set; }
    public Action? NextTab { get; set; }
    public Action? PreviousTab { get; set; }

    /// <summary>
    /// 1-based tab selection callback invoked for Alt+1..9, Cmd+6..9,
    /// and Cmd+1..5 when <see cref="SetViewMode"/> is null.
    /// </summary>
    public Action<int>? SelectTabByNumber { get; set; }

    // Navigation
    public Action? PathInput { get; set; }
    public Action? Home { get; set; }
    public Action? Up { get; set; }
    public Action? Back { get; set; }
    public Action? Forward { get; set; }
    public Action? Refresh { get; set; }

    // File Ops
    public Action? Copy { get; set; }
    public Action? Cut { get; set; }
    public Action? Paste { get; set; }
    public Action? Duplicate { get; set; }
    public Action? Rename { get; set; }
    public Action? Delete { get; set; }
    public Action? SelectAll { get; set; }
    public Action? Undo { get; set; }
    public Action? Open { get; set; }
    public Action? NewFolder { get; set; }
    public Action? NewFile { get; set; }
    public Action? CopyPath { get; set; }
    public Action? BatchRename { get; set; }

    // Views & Panels
    public Action? QuickPreview { get; set; }
    public Action? TogglePreviewPane { get; set; }
    public Action? ToggleInfoPanel { get; set; }
    public Action? OpenSettings { get; set; }

    /// <summary>
    /// View mode callback invoked for Cmd+1..5 (List, Grid, Tree, Column, Gallery).
    /// When null, Cmd+1..5 fall back to <see cref="SelectTabByNumber"/>.
    /// </summary>
    public Action<ViewMode>? SetViewMode { get; set; }

    public Action? ToggleSidebar { get; set; }
    public Action? ToggleCopilot { get; set; }
    public Action? ToggleFileDelivery { get; set; }
    public Action? OpenTrash { get; set; }

    // Scope & Availability
    public Func<string, bool>? CanExecuteFileShortcut { get; set; }
    public bool IsOverlayOpen { get; set; }
    public bool IsFilePage { get; set; } = true;

    // Escape Cascade (each returns true to stop propagation to lower layers)
    public Func<bool>? DismissContextMenu { get; set; }
    public Func<bool>? DismissModal { get; set; }
    public Func<bool>? DismissSuperPreview { get; set; }
    public Func<bool>? DismissGlobalSearch { get; set; }
    public Func<bool>? DismissToolbarPopovers { get; set; }
    public Func<bool>? CancelInlineRename { get; set; }
    public Func<bool>? ClearSearch { get; set; }
    public Func<bool>? TryEscape { get; set; }
}

/// <summary>
/// Centralized keyboard shortcut dispatcher for the AwAUI shell.
/// Matches <see cref="IShortcutService"/> bindings (including user remaps and clears)
/// with built-in macOS/cross-platform defaults, TextBox safety, and a layered Escape cascade.
/// </summary>
public sealed class ShortcutDispatcher
{
    private readonly IShortcutService? _shortcuts;
    private static readonly Dictionary<string, ShortcutBinding[]> FallbackDefaults = BuildFallbackDefaults();

    public ShortcutDispatcher() : this(null)
    {
    }

    internal ShortcutDispatcher(IShortcutService? shortcuts)
    {
        _shortcuts = shortcuts;
    }

    /// <summary>
    /// Evaluates whether the given file-list shortcut command can execute for <paramref name="vm"/>,
    /// replicating legacy <c>Views/FileListView.Shortcuts.cs</c>.
    /// </summary>
    internal static bool CanExecuteFileCommand(FileListViewModel vm, string id)
        => FileShortcutPolicy.CanExecute(vm, id);

    /// <summary>
    /// Maps an AwAUI key string to <see cref="Avalonia.Input.Key"/>.
    /// </summary>
    public static bool TryMapKey(string? awKey, out Key key)
    {
        key = Key.None;
        if (string.IsNullOrEmpty(awKey)) return false;

        // Check literal space before trimming whitespace.
        if (awKey == " ")
        {
            key = Key.Space;
            return true;
        }

        var raw = awKey.Trim();
        if (raw.Length == 0) return false;

        // Bare modifier names are never dispatchable shortcut keys.
        if (raw is "Shift" or "Control" or "Alt" or "Meta" or "Super" or "Command" or "OS" or "AltGraph")
            return false;

        // Single ASCII letters and digits.
        if (raw.Length == 1)
        {
            var c = raw[0];
            if (c is >= 'a' and <= 'z')
            {
                key = Key.A + (c - 'a');
                return true;
            }
            if (c is >= 'A' and <= 'Z')
            {
                key = Key.A + (c - 'A');
                return true;
            }
            if (c is >= '0' and <= '9')
            {
                key = Key.D0 + (c - '0');
                return true;
            }
        }

        // Physical DOM code formats ("KeyA".."KeyZ", "Digit0".."Digit9").
        if (raw.Length == 4 && raw.StartsWith("Key", StringComparison.OrdinalIgnoreCase))
        {
            var c = char.ToUpperInvariant(raw[3]);
            if (c is >= 'A' and <= 'Z')
            {
                key = Key.A + (c - 'A');
                return true;
            }
        }
        if (raw.Length == 6 && raw.StartsWith("Digit", StringComparison.OrdinalIgnoreCase))
        {
            var c = raw[5];
            if (c is >= '0' and <= '9')
            {
                key = Key.D0 + (c - '0');
                return true;
            }
        }

        key = raw switch
        {
            "ArrowUp" or "Up" => Key.Up,
            "ArrowDown" or "Down" => Key.Down,
            "ArrowLeft" or "Left" => Key.Left,
            "ArrowRight" or "Right" => Key.Right,
            "Enter" or "Return" or "NumpadEnter" => Key.Enter,
            "Escape" or "Esc" => Key.Escape,
            "Tab" => Key.Tab,
            "Backspace" or "Back" => Key.Back,
            "Delete" or "Del" => Key.Delete,
            "Insert" => Key.Insert,
            "Space" or "Spacebar" => Key.Space,
            "Home" => Key.Home,
            "End" => Key.End,
            "PageUp" => Key.PageUp,
            "PageDown" => Key.PageDown,
            "[" or "{" or "BracketLeft" or "OemOpenBrackets" or "Oem4" => Key.OemOpenBrackets,
            "]" or "}" or "BracketRight" or "OemCloseBrackets" or "Oem6" => Key.OemCloseBrackets,
            "," or "<" or "Comma" or "OemComma" => Key.OemComma,
            "." or ">" or "Period" or "OemPeriod" => Key.OemPeriod,
            "-" or "_" or "Minus" or "OemMinus" => Key.OemMinus,
            "=" or "+" or "Equal" or "OemPlus" => Key.OemPlus,
            "/" or "?" or "Slash" or "OemQuestion" or "Oem2" => Key.OemQuestion,
            ";" or ":" or "Semicolon" or "OemSemicolon" or "Oem1" => Key.OemSemicolon,
            "'" or "\"" or "Quote" or "OemQuotes" or "Oem7" => Key.OemQuotes,
            "\\" or "|" or "Backslash" or "OemBackslash" or "Oem5" => Key.OemBackslash,
            "`" or "~" or "Backquote" or "OemTilde" or "Oem3" => Key.OemTilde,
            _ => Key.None
        };
        if (key != Key.None) return true;

        if (Enum.TryParse<Key>(raw, ignoreCase: true, out var parsed)
            && parsed != Key.None
            && !IsModifierKey(parsed))
        {
            key = parsed;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Maps AwAUI <see cref="AwKeyModifiers"/> flags to <see cref="Avalonia.Input.KeyModifiers"/>.
    /// </summary>
    public static KeyModifiers MapModifiers(AwKeyModifiers mods)
    {
        var result = KeyModifiers.None;
        if (mods.HasFlag(AwKeyModifiers.Control)) result |= KeyModifiers.Control;
        if (mods.HasFlag(AwKeyModifiers.Alt)) result |= KeyModifiers.Alt;
        if (mods.HasFlag(AwKeyModifiers.Shift)) result |= KeyModifiers.Shift;
        if (mods.HasFlag(AwKeyModifiers.Meta)) result |= KeyModifiers.Meta;
        return result;
    }

    /// <summary>
    /// Returns true when the event target is (or is nested inside) a text input element.
    /// </summary>
    public static bool IsTextInputElement(object? target)
    {
        if (target is null) return false;
        if (target is AwInput or AwInputElement) return true;

        if (target is AwElement el)
        {
            for (AwElement? cur = el; cur != null; cur = cur.Parent)
            {
                if (cur is AwInputElement) return true;
                if (cur.CustomTextInputClient != null) return true;
                if (cur.Role == AwRole.TextBox) return true;
                if (string.Equals(cur.Tag, "input", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cur.Tag, "textarea", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Dispatches an AwAUI <see cref="AwKeyEvent"/> against configured shortcuts and calls
    /// <see cref="global::AwAUI.UI.Event.StopPropagation"/> and
    /// <see cref="global::AwAUI.UI.Event.PreventDefault"/> when handled.
    /// </summary>
    public bool HandleKeyDown(AwKeyEvent e, ShortcutCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(callbacks);

        if (e.IsComposing || e.DefaultPrevented) return false;

        var isTextInput = IsTextInputElement(e.Target);
        var effectiveKey = e.Key;
        if (string.IsNullOrEmpty(effectiveKey) && e.PhysicalKey == global::AwAUI.Platform.PhysicalKey.Space)
            effectiveKey = "Space";
        else if (e.PhysicalKey == global::AwAUI.Platform.PhysicalKey.Space && effectiveKey is " " or "Spacebar")
            effectiveKey = "Space";
        var handled = HandleKeyDown(effectiveKey, e.Modifiers, isTextInput, callbacks);
        if (handled)
        {
            e.PreventDefault();
            e.StopPropagation();
        }
        return handled;
    }

    /// <summary>
    /// Dispatches a raw key name, modifier mask, and text-input flag against configured shortcuts.
    /// Ideal for deterministic unit testing without UI event boilerplate.
    /// </summary>
    public bool HandleKeyDown(string key, AwKeyModifiers modifiers, bool isTextInput, ShortcutCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(callbacks);

        if (_shortcuts?.IsRecording == true) return false;
        if (!TryMapKey(key, out var mappedKey)) return false;

        var mappedMods = MapModifiers(modifiers);
        var args = new KeyEventArgs { Key = mappedKey, KeyModifiers = mappedMods };

        // 1. Escape cascade always runs first, even inside text inputs or overlays.
        if (mappedKey == Key.Escape && mappedMods == KeyModifiers.None)
        {
            return TryRunEscapeCascade(callbacks);
        }

        // 2. Overlay guard: no background file or shell shortcut penetrates an open overlay.
        if (callbacks.IsOverlayOpen)
        {
            return false;
        }

        // 3. TextBox safety: preserve native input editing, navigation, and bare keys.
        if (isTextInput)
        {
            return HandleTextInputSafeShortcut(args, callbacks);
        }

        // 4. Configured IShortcutService bindings (with fallback only for undefined IDs).
        if (TryDispatchConfiguredShortcuts(args, callbacks))
        {
            return true;
        }

        // 5. Built-in macOS / cross-platform convenience defaults when unclaimed by IShortcutService.
        return TryDispatchConvenienceDefaults(args, callbacks);
    }

    private static bool TryRunEscapeCascade(ShortcutCallbacks cb)
    {
        if (cb.DismissContextMenu?.Invoke() == true) return true;
        if (cb.DismissModal?.Invoke() == true) return true;
        if (cb.DismissSuperPreview?.Invoke() == true) return true;
        if (cb.DismissGlobalSearch?.Invoke() == true) return true;
        if (cb.DismissToolbarPopovers?.Invoke() == true) return true;
        if (cb.CancelInlineRename?.Invoke() == true) return true;
        if (cb.ClearSearch?.Invoke() == true) return true;
        if (cb.TryEscape?.Invoke() == true) return true;
        return false;
    }

    private bool HandleTextInputSafeShortcut(KeyEventArgs args, ShortcutCallbacks cb)
    {
        // Standard text editing chords (Cmd/Ctrl+A/C/X/V/Z, Cmd/Ctrl+Shift+Z) always belong to the input.
        if (IsTextEditingGesture(args)) return false;

        // Do not hijack bare keys, Shift+letter, Backspace, Delete, Space, Arrow keys, Enter, Home/End, PageUp/Down, Tab.
        var hasPrimaryOrCtrl = (args.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control)) != 0;
        var hasAlt = args.KeyModifiers.HasFlag(KeyModifiers.Alt);
        if (!hasPrimaryOrCtrl && !hasAlt)
            return false;

        // Preserve word/line navigation & deletion inside text inputs.
        if (args.Key is Key.Back or Key.Delete or Key.Enter or Key.Space
            or Key.Left or Key.Right or Key.Up or Key.Down
            or Key.Home or Key.End or Key.PageUp or Key.PageDown)
        {
            return false;
        }

        // Only allow non-text global shortcuts while focused inside a text input.
        if (Matches(ShortcutIds.GlobalSearch, args) && Invoke(cb.GlobalSearch)) return true;
        if (Matches(ShortcutIds.PageSearch, args) && Invoke(cb.PageSearch)) return true;
        if (Matches(ShortcutIds.NewTab, args) && Invoke(cb.NewTab)) return true;
        if (Matches(ShortcutIds.CloseTab, args) && Invoke(cb.CloseTab)) return true;
        if (Matches(ShortcutIds.NextTab, args) && Invoke(cb.NextTab)) return true;
        if (Matches(ShortcutIds.PreviousTab, args) && Invoke(cb.PreviousTab)) return true;
        if (Matches(ShortcutIds.PathInput, args) && Invoke(cb.PathInput)) return true;
        if (Matches(ShortcutIds.GitWorkspace, args) && Invoke(cb.GitWorkspace)) return true;

        var primary = PrimaryModifier;
        if (args.Key == Key.OemComma && args.KeyModifiers == primary
            && !IsClaimedByConfiguredShortcut(args)
            && Invoke(cb.OpenSettings))
        {
            return true;
        }
        if (args.Key == Key.OemOpenBrackets && args.KeyModifiers == (primary | KeyModifiers.Shift)
            && CanUseConvenienceAlias(ShortcutIds.PreviousTab, args)
            && Invoke(cb.PreviousTab))
        {
            return true;
        }
        if (args.Key == Key.OemCloseBrackets && args.KeyModifiers == (primary | KeyModifiers.Shift)
            && CanUseConvenienceAlias(ShortcutIds.NextTab, args)
            && Invoke(cb.NextTab))
        {
            return true;
        }

        return false;
    }

    private bool TryDispatchConfiguredShortcuts(KeyEventArgs args, ShortcutCallbacks cb)
    {
        // Search & Tabs (global shell scope)
        if (Matches(ShortcutIds.PageSearch, args) && Invoke(cb.PageSearch)) return true;
        if (Matches(ShortcutIds.GlobalSearch, args) && Invoke(cb.GlobalSearch)) return true;
        if (Matches(ShortcutIds.GitWorkspace, args) && Invoke(cb.GitWorkspace)) return true;
        if (Matches(ShortcutIds.NewTab, args) && Invoke(cb.NewTab)) return true;
        if (Matches(ShortcutIds.CloseTab, args) && Invoke(cb.CloseTab)) return true;
        if (Matches(ShortcutIds.NextTab, args) && Invoke(cb.NextTab)) return true;
        if (Matches(ShortcutIds.PreviousTab, args) && Invoke(cb.PreviousTab)) return true;

        // Global / History Navigation
        if (Matches(ShortcutIds.PathInput, args) && Invoke(cb.PathInput)) return true;
        if (Matches(ShortcutIds.Home, args) && FileShortcutPolicy.CanInvokeHome(cb) && Invoke(cb.Home)) return true;
        if (Matches(ShortcutIds.Back, args) && FileShortcutPolicy.CanInvokeHistoryNavigation(ShortcutIds.Back, cb) && Invoke(cb.Back)) return true;
        if (Matches(ShortcutIds.Forward, args) && FileShortcutPolicy.CanInvokeHistoryNavigation(ShortcutIds.Forward, cb) && Invoke(cb.Forward)) return true;

        // File-page scoped commands never run behind non-file pages (Git, Settings, Home, custom pages).
        if (!cb.IsFilePage) return false;

        if (Matches(ShortcutIds.Up, args) && TryInvokeFile(ShortcutIds.Up, args, cb.Up, cb)) return true;
        if (Matches(ShortcutIds.UpKey, args) && TryInvokeFile(ShortcutIds.UpKey, args, cb.Up, cb)) return true;
        if (Matches(ShortcutIds.Refresh, args) && TryInvokeFile(ShortcutIds.Refresh, args, cb.Refresh, cb)) return true;

        // File Ops
        if (Matches(ShortcutIds.Copy, args) && TryInvokeFile(ShortcutIds.Copy, args, cb.Copy, cb)) return true;
        if (Matches(ShortcutIds.Cut, args) && TryInvokeFile(ShortcutIds.Cut, args, cb.Cut, cb)) return true;
        if (Matches(ShortcutIds.Paste, args) && TryInvokeFile(ShortcutIds.Paste, args, cb.Paste, cb)) return true;
        if (Matches(ShortcutIds.Rename, args) && TryInvokeFile(ShortcutIds.Rename, args, cb.Rename, cb)) return true;
        if (Matches(ShortcutIds.Delete, args) && TryInvokeFile(ShortcutIds.Delete, args, cb.Delete, cb)) return true;
        if (Matches(ShortcutIds.Trash, args) && TryInvokeFile(ShortcutIds.Trash, args, cb.Delete, cb)) return true;
        if (Matches(ShortcutIds.SelectAll, args) && TryInvokeFile(ShortcutIds.SelectAll, args, cb.SelectAll, cb)) return true;
        if (Matches(ShortcutIds.Undo, args) && Invoke(cb.Undo)) return true;
        if (Matches(ShortcutIds.Open, args) && TryInvokeFile(ShortcutIds.Open, args, cb.Open, cb)) return true;
        if (Matches(ShortcutIds.NewFolder, args) && TryInvokeFile(ShortcutIds.NewFolder, args, cb.NewFolder, cb)) return true;
        if (Matches(ShortcutIds.NewFile, args) && TryInvokeFile(ShortcutIds.NewFile, args, cb.NewFile, cb)) return true;
        if (Matches(ShortcutIds.CopyPath, args) && TryInvokeFile(ShortcutIds.CopyPath, args, cb.CopyPath, cb)) return true;
        if (Matches(ShortcutIds.BatchRename, args) && TryInvokeFile(ShortcutIds.BatchRename, args, cb.BatchRename, cb)) return true;

        // Views & Panels
        if (Matches(ShortcutIds.Info, args) && TryInvokeFile(ShortcutIds.Info, args, cb.ToggleInfoPanel, cb)) return true;
        if (Matches(ShortcutIds.Preview, args) && TryInvokeFile(ShortcutIds.Preview, args, cb.QuickPreview, cb)) return true;
        if (Matches(ShortcutIds.PreviewPane, args) && TryInvokeFile(ShortcutIds.PreviewPane, args, cb.TogglePreviewPane, cb)) return true;

        return false;
    }

    private bool TryDispatchConvenienceDefaults(KeyEventArgs args, ShortcutCallbacks cb)
    {
        // Never allow convenience defaults to override or steal a gesture claimed by IShortcutService.
        if (IsClaimedByConfiguredShortcut(args)) return false;

        var primary = PrimaryModifier;
        var key = args.Key;
        var mods = args.KeyModifiers;

        // Cmd+D: Duplicate (file page only)
        if (key == Key.D && mods == primary && FileShortcutPolicy.CanInvokeDuplicate(cb) && Invoke(cb.Duplicate))
            return true;

        // Cmd+,: Open Settings
        if (key == Key.OemComma && mods == primary && Invoke(cb.OpenSettings)) return true;

        // Cmd+Shift+[ / ]: Previous / Next Tab (only when not disabled or custom-rebound)
        if (key == Key.OemOpenBrackets && mods == (primary | KeyModifiers.Shift)
            && CanUseConvenienceAlias(ShortcutIds.PreviousTab, args)
            && Invoke(cb.PreviousTab))
        {
            return true;
        }
        if (key == Key.OemCloseBrackets && mods == (primary | KeyModifiers.Shift)
            && CanUseConvenienceAlias(ShortcutIds.NextTab, args)
            && Invoke(cb.NextTab))
        {
            return true;
        }

        // Cmd+Alt+S: Toggle Sidebar (Finder convention)
        if (key == Key.S && mods == (primary | KeyModifiers.Alt) && Invoke(cb.ToggleSidebar)) return true;

        // F5: Refresh (file page only, and only when Refresh is not disabled or custom-rebound)
        if (key == Key.F5 && mods == KeyModifiers.None
            && CanUseConvenienceAlias(ShortcutIds.Refresh, args)
            && TryInvokeFile(ShortcutIds.Refresh, args, cb.Refresh, cb))
        {
            return true;
        }

        // Cmd+1..5: SetViewMode on file pages (List, Grid, Tree, Column, Gallery),
        // or SelectTabByNumber when SetViewMode is null.
        // Cmd+6..9: SelectTabByNumber.
        if (mods == primary && key is >= Key.D1 and <= Key.D9)
        {
            var number = (int)key - (int)Key.D0;
            if (number <= 5 && cb.SetViewMode != null)
            {
                if (!cb.IsFilePage) return false;
                var mode = number switch
                {
                    1 => ViewMode.List,
                    2 => ViewMode.Grid,
                    3 => ViewMode.Tree,
                    4 => ViewMode.Column,
                    _ => ViewMode.Gallery
                };
                cb.SetViewMode(mode);
                return true;
            }
            if (cb.SelectTabByNumber != null)
            {
                cb.SelectTabByNumber(number);
                return true;
            }
        }

        // Alt+1..9: SelectTabByNumber
        if (mods == KeyModifiers.Alt && key is >= Key.D1 and <= Key.D9 && cb.SelectTabByNumber != null)
        {
            cb.SelectTabByNumber((int)key - (int)Key.D0);
            return true;
        }

        return false;
    }

    private static bool TryInvokeFile(string id, KeyEventArgs args, Action? action, ShortcutCallbacks cb)
        => FileShortcutPolicy.CanInvokeFileCommand(id, args, cb) && Invoke(action);

    private ShortcutDefinition? FindDefinition(string id)
    {
        if (_shortcuts is null) return null;
        var defs = _shortcuts.Definitions;
        for (var i = 0; i < defs.Count; i++)
        {
            if (string.Equals(defs[i].Id, id, StringComparison.Ordinal))
                return defs[i];
        }
        return null;
    }

    private bool HasDefinition(string id) => FindDefinition(id) != null;

    private bool IsClaimedByConfiguredShortcut(KeyEventArgs args)
    {
        if (_shortcuts is null) return false;
        const ShortcutScope activeShellScopes = ShortcutScope.Browser | ShortcutScope.Delivery;
        var defs = _shortcuts.Definitions;
        for (var i = 0; i < defs.Count; i++)
        {
            var def = defs[i];
            if ((def.Scope & activeShellScopes) == 0) continue;
            if (_shortcuts.Matches(def.Id, args)) return true;
        }
        return false;
    }

    private bool CanUseConvenienceAlias(string id, KeyEventArgs args)
    {
        if (_shortcuts is null) return true;
        if (IsClaimedByConfiguredShortcut(args)) return false;
        var def = FindDefinition(id);
        if (def is null) return true;
        var current = _shortcuts.GetBindings(id);
        if (current.Count == 0) return false;
        return BindingsEqual(current, def.Defaults);
    }

    private static bool BindingsEqual(IReadOnlyList<ShortcutBinding> current, IReadOnlyList<ShortcutBinding> defaults)
    {
        if (current.Count != defaults.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            if (current[i] != defaults[i]) return false;
        }
        return true;
    }

    internal bool CaptureRecording(string? key, AwKeyModifiers modifiers, global::AwAUI.UI.Window? sourceWindow = null)
    {
        if (_shortcuts is null || !_shortcuts.IsRecording) return false;
        if (!ShortcutRecordingOwnership.AllowsCapture(_shortcuts, sourceWindow)) return false;
        // Swallow modifier-only strokes too, keeping the recording active.
        if (TryMapKey(key, out var mapped)) _shortcuts.Capture(mapped, MapModifiers(modifiers));
        return true;
    }

    internal bool MatchesFullScreen(string? key, AwKeyModifiers modifiers, bool isTextInput)
    {
        if (_shortcuts?.IsRecording == true || !TryMapKey(key, out var mapped)) return false;
        var mods = MapModifiers(modifiers);
        var args = new KeyEventArgs { Key = mapped, KeyModifiers = mods };
        if (isTextInput && (IsTextEditingGesture(args)
            || ((mods & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) == 0
                && mapped is not (>= Key.F1 and <= Key.F12))))
        {
            return false;
        }
        return Matches(ShortcutIds.FullScreen, args);
    }

    private bool Matches(string id, KeyEventArgs args)
    {
        if (_shortcuts != null && HasDefinition(id))
        {
            // Strictly honor the service's bindings (including user remaps and cleared empty bindings).
            return _shortcuts.Matches(id, args);
        }

        if (_shortcuts != null && IsClaimedByConfiguredShortcut(args))
            return false;

        if (FallbackDefaults.TryGetValue(id, out var defaults))
        {
            for (var i = 0; i < defaults.Length; i++)
            {
                if (defaults[i].Matches(args)) return true;
            }
        }
        return false;
    }

    private static bool Invoke(Action? action)
    {
        if (action is null) return false;
        action();
        return true;
    }

    private static bool IsTextEditingGesture(KeyEventArgs e)
        => e.Key is Key.C or Key.X or Key.V or Key.A or Key.Z
           && (e.KeyModifiers is KeyModifiers.Meta or KeyModifiers.Control
               || (e.Key == Key.Z && e.KeyModifiers is (KeyModifiers.Meta | KeyModifiers.Shift)
                   or (KeyModifiers.Control | KeyModifiers.Shift)));

    private static bool IsModifierKey(Key key)
        => key is Key.LWin or Key.RWin or Key.LeftCtrl or Key.RightCtrl
            or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift;

    private static KeyModifiers PrimaryModifier
        => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private static Dictionary<string, ShortcutBinding[]> BuildFallbackDefaults()
    {
        var isMac = OperatingSystem.IsMacOS();
        var cmd = PrimaryModifier;
        const KeyModifiers shift = KeyModifiers.Shift;
        var map = new Dictionary<string, ShortcutBinding[]>(StringComparer.Ordinal);

        void Add(string id, Key key, KeyModifiers? mods = null, params ShortcutBinding[] aliases)
        {
            var list = new List<ShortcutBinding>(1 + aliases.Length) { new(key, mods ?? cmd) };
            list.AddRange(aliases);
            map[id] = list.ToArray();
        }

        Add(ShortcutIds.FullScreen, isMac ? Key.F : Key.F11,
            isMac ? cmd | KeyModifiers.Control : KeyModifiers.None);

        // Search & Tabs
        Add(ShortcutIds.PageSearch, Key.F);
        Add(ShortcutIds.GlobalSearch, Key.K, cmd, new ShortcutBinding(Key.F, cmd | shift));
        Add(ShortcutIds.GitWorkspace, Key.G, cmd | shift);
        Add(ShortcutIds.NewTab, Key.T);
        Add(ShortcutIds.CloseTab, Key.W);
        Add(ShortcutIds.NextTab, Key.Tab, KeyModifiers.Control,
            new ShortcutBinding(Key.OemCloseBrackets, cmd | shift));
        Add(ShortcutIds.PreviousTab, Key.Tab, KeyModifiers.Control | shift,
            new ShortcutBinding(Key.OemOpenBrackets, cmd | shift));

        // Navigation
        Add(ShortcutIds.PathInput, Key.L);
        Add(ShortcutIds.Home, Key.H, cmd | shift,
            isMac ? [new ShortcutBinding(Key.H, KeyModifiers.Control | shift)] : []);
        Add(ShortcutIds.Up, Key.Up, isMac ? cmd : KeyModifiers.Alt,
            isMac ? [new ShortcutBinding(Key.Up, KeyModifiers.Control)] : []);
        Add(ShortcutIds.UpKey, Key.Back, KeyModifiers.None);
        Add(ShortcutIds.Back, isMac ? Key.OemOpenBrackets : Key.Left, isMac ? cmd : KeyModifiers.Alt,
            isMac
                ? [new ShortcutBinding(Key.OemOpenBrackets, KeyModifiers.Control)]
                : [new ShortcutBinding(Key.OemOpenBrackets, cmd)]);
        Add(ShortcutIds.Forward, isMac ? Key.OemCloseBrackets : Key.Right, isMac ? cmd : KeyModifiers.Alt,
            isMac
                ? [new ShortcutBinding(Key.OemCloseBrackets, KeyModifiers.Control), new ShortcutBinding(Key.Right, cmd)]
                : [new ShortcutBinding(Key.OemCloseBrackets, cmd)]);
        Add(ShortcutIds.Refresh, Key.R, cmd,
            isMac
                ? [new ShortcutBinding(Key.R, KeyModifiers.Control), new ShortcutBinding(Key.F5, KeyModifiers.None)]
                : [new ShortcutBinding(Key.F5, KeyModifiers.None)]);

        // File Ops
        foreach (var (id, key, mods) in new[]
        {
            (ShortcutIds.Copy, Key.C, cmd),
            (ShortcutIds.Cut, Key.X, cmd),
            (ShortcutIds.Paste, Key.V, cmd),
            (ShortcutIds.SelectAll, Key.A, cmd),
            (ShortcutIds.Open, Key.O, cmd),
            (ShortcutIds.Info, Key.I, cmd),
            (ShortcutIds.NewFile, Key.N, cmd),
            (ShortcutIds.NewFolder, Key.N, cmd | shift),
            (ShortcutIds.BatchRename, Key.R, cmd | shift),
            (ShortcutIds.CopyPath, Key.C, cmd | shift),
            (ShortcutIds.Trash, Key.Back, cmd),
            (ShortcutIds.PreviewPane, Key.P, cmd | shift)
        })
        {
            var aliases = new List<ShortcutBinding>();
            if (isMac)
                aliases.Add(new ShortcutBinding(key, (mods & ~cmd) | KeyModifiers.Control));
            else if (id == ShortcutIds.Open)
                aliases.Add(new ShortcutBinding(Key.Enter, KeyModifiers.None));
            Add(id, key, mods, aliases.ToArray());
        }
        Add(ShortcutIds.Undo, Key.Z);
        Add(ShortcutIds.Rename, isMac ? Key.Enter : Key.F2, KeyModifiers.None);
        Add(ShortcutIds.Preview, Key.Space, KeyModifiers.None);
        Add(ShortcutIds.Delete, Key.Delete, KeyModifiers.None);

        return map;
    }
}
