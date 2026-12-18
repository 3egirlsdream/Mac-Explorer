using System;
using System.Text;
using Avalonia.Input;

namespace MacExplorer.Platforms.Abstractions;

/// <summary>
/// Platform-aware shortcut conventions (Cmd/glyphs on macOS, Ctrl/text labels on Windows).
/// </summary>
public static class PlatformShortcuts
{
    public static KeyModifiers PrimaryModifier => OperatingSystem.IsMacOS()
        ? KeyModifiers.Meta
        : KeyModifiers.Control;

    public static string PrimaryModifierLabel => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";

    public static string FormatModifiersAndKey(KeyModifiers modifiers, Key key)
    {
        if (OperatingSystem.IsMacOS())
        {
            var sb = new StringBuilder();
            if (modifiers.HasFlag(KeyModifiers.Control)) sb.Append("Control + ");
            if (modifiers.HasFlag(KeyModifiers.Alt)) sb.Append('⌥');
            if (modifiers.HasFlag(KeyModifiers.Shift)) sb.Append('⇧');
            if (modifiers.HasFlag(KeyModifiers.Meta)) sb.Append('⌘');
            sb.Append(FormatKeyName(key, macOS: true));
            return sb.ToString();
        }

        var parts = new System.Collections.Generic.List<string>(4);
        if (modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
        parts.Add(FormatKeyName(key, macOS: false));
        return string.Join("+", parts);
    }

    private static string FormatKeyName(Key key, bool macOS) => key switch
    {
        Key.Back => macOS ? "⌫" : "Backspace",
        Key.Delete => macOS ? "⌦" : "Del",
        Key.Return => macOS ? "↩" : "Enter",
        Key.Escape => "Esc",
        Key.Space => "Space",
        Key.OemComma => ",",
        Key.OemPeriod => ".",
        Key.OemQuestion => "/",
        Key.OemOpenBrackets => "[",
        Key.OemCloseBrackets => "]",
        Key.OemPlus => "+",
        Key.OemMinus => "-",
        >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
        _ => key.ToString()
    };
}
