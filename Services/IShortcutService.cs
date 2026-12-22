using Avalonia.Input;

namespace MacExplorer.Services;

[Flags]
internal enum ShortcutScope { Browser = 1, Delivery = 2, Editor = 4, Dialog = 8, Text = 16, Git = 32, All = 63 }

internal sealed record ShortcutBinding(Key Key, KeyModifiers Modifiers)
{
    public bool Matches(KeyEventArgs e) => Key == e.Key && Modifiers == e.KeyModifiers;
    public KeyGesture Gesture => new(Key, Modifiers);
    public string Display
    {
        get
        {
            if (OperatingSystem.IsMacOS())
            {
                return (Modifiers.HasFlag(KeyModifiers.Control) ? "Control + " : "") +
                       (Modifiers.HasFlag(KeyModifiers.Alt) ? "⌥" : "") +
                       (Modifiers.HasFlag(KeyModifiers.Shift) ? "⇧" : "") +
                       (Modifiers.HasFlag(KeyModifiers.Meta) ? "⌘" : "") + KeyDisplay;
            }

            var parts = new List<string>(4);
            if (Modifiers.HasFlag(KeyModifiers.Control)) parts.Add("Ctrl");
            if (Modifiers.HasFlag(KeyModifiers.Alt)) parts.Add("Alt");
            if (Modifiers.HasFlag(KeyModifiers.Shift)) parts.Add("Shift");
            if (Modifiers.HasFlag(KeyModifiers.Meta)) parts.Add("Win");
            parts.Add(KeyDisplay);
            return string.Join("+", parts);
        }
    }
    public string KeyDisplay => Key switch
        {
            Key.Back => OperatingSystem.IsMacOS() ? "⌫" : "Backspace",
            Key.Delete => OperatingSystem.IsMacOS() ? "⌦" : "Del",
            Key.Enter => OperatingSystem.IsMacOS() ? "↩" : "Enter",
            Key.Space => Impl.LocalizationText.Get("空格"),
            Key.Tab => "Tab", Key.Escape => "Esc", Key.Up => "↑", Key.Down => "↓",
            Key.Left => "←", Key.Right => "→", Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]",
            Key.OemComma => ",", Key.OemPeriod => ".", Key.OemMinus => "−", Key.OemPlus => "=",
            Key.OemQuestion => "/", Key.OemSemicolon => ";", Key.OemQuotes => "'",
            Key.OemBackslash => "\\", Key.OemTilde => "`",
            >= Key.D0 and <= Key.D9 => ((int)Key - (int)Key.D0).ToString(),
            _ => Key.ToString()
        };
}

internal sealed record ShortcutDefinition(string Id, string Name, string Group, ShortcutScope Scope,
    IReadOnlyList<ShortcutBinding> Defaults, bool IsEditable = true, string? Context = null)
{
    public string DisplayName => Impl.LocalizationText.Get(Name);
    public string DisplayGroup => Impl.LocalizationText.Get(Group);
    public string? DisplayContext => Context is null ? null : Impl.LocalizationText.Get(Context);
}

internal interface IShortcutService
{
    event Action? Changed;
    event Action? RecordingChanged;
    IReadOnlyList<ShortcutDefinition> Definitions { get; }
    IReadOnlyList<ShortcutBinding> GetBindings(string id);
    string GetDisplay(string id);
    bool Matches(string id, KeyEventArgs e);
    bool TrySet(string id, ShortcutBinding binding, out string? error);
    bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict);
    bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error);
    bool TryClear(string id, out string? error);
    bool TryReset(string id, out string? error);
    void ResetAll();
    bool HintsEnabled { get; set; }
    bool IsRecording { get; }
    IDisposable BeginRecording(Action<Key, KeyModifiers> capture);
    bool Capture(Key key, KeyModifiers modifiers);
}

internal static class ShortcutIds
{
    public const string PageSearch = "search.page", GlobalSearch = "search.global", NewTab = "tab.new",
        CloseTab = "tab.close", PathInput = "navigation.path", Undo = "file.undo", Copy = "file.copy",
        Cut = "file.cut", Paste = "file.paste", SelectAll = "file.select-all", Open = "file.open",
        Refresh = "navigation.refresh", Info = "file.info", NewFile = "file.new", NewFolder = "file.new-folder",
        BatchRename = "file.batch-rename", CopyPath = "file.copy-path", Home = "navigation.home",
        Up = "navigation.up", UpKey = "fixed.up", Back = "navigation.back", Forward = "navigation.forward",
        PreviewPane = "view.preview", Trash = "file.trash", Delete = "fixed.delete",
        Rename = "fixed.rename", Preview = "fixed.preview", FullScreen = "window.fullscreen",
        NextTab = "fixed.next-tab", PreviousTab = "fixed.previous-tab", GitWorkspace = "git.workspace",
        GitChanges = "fixed.git-changes", GitHistory = "fixed.git-history", GitPull = "fixed.git-pull",
        GitPush = "fixed.git-push", GitRefresh = "fixed.git-refresh", GitReload = "git.reload",
        GitStage = "fixed.git-stage", GitCommit = "fixed.git-commit",
        EditorSave = "editor.save", EditorSaveAs = "editor.save-as", EditorClose = "editor.close",
        EditorFind = "editor.find", EditorFindNext = "editor.find-next", EditorFindPrevious = "editor.find-previous",
        EditorBold = "editor.bold", EditorItalic = "editor.italic", EditorLink = "editor.link";
}
