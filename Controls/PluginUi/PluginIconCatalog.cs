using MacExplorer.Assets;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Maps semantic plugin icon keys to the app's unified Fluent UI System Icons SVG paths.
/// </summary>
public static class PluginIconCatalog
{
    public static string Resolve(string? key) => (key ?? "").Trim().ToLowerInvariant() switch
    {
        "git" or "git-branch" or "branch" or "vcs" => Icons.GitBranch,
        "svn" or "subversion" => Icons.SvnTrunk,
        "history" or "log" => Icons.History,
        "refresh" or "sync" or "reload" => Icons.Refresh,
        "plus" or "add" => Icons.Plus,
        "minus" or "subtract" or "remove" => Icons.Subtract,
        "undo" or "revert" or "discard" => Icons.ArrowUndo,
        "redo" => Icons.ArrowRedo,
        "folder" => Icons.Folder,
        "file" or "document" => Icons.File,
        "terminal" or "console" => Icons.Terminal,
        "pin" => Icons.Pin,
        "unpin" => Icons.PinOff,
        "down" or "pull" or "update" or "download" => Icons.Down,
        "up" or "push" or "upload" or "commit" => Icons.Up,
        "warning" or "conflict" => Icons.Warning,
        "error" => Icons.ErrorCircle,
        "check" or "checkmark" or "clean" or "resolve" => Icons.CheckmarkCircle,
        "copy" => Icons.Copy,
        "location" or "reveal" => Icons.Location,
        "search" => Icons.Search,
        "close" or "clear" => Icons.Close,
        "image" or "photo" => Icons.Image,
        "compare" or "split" or "curtain" => Icons.SplitVertical,
        "convert" or "swap" => Icons.Convert,
        "checkerboard" => Icons.Checkerboard,
        "eye" or "preview" or "diff" => Icons.Eye,
        "play" => Icons.Play,
        "pause" => Icons.Pause,
        "stop" => Icons.Stop,
        "save" or "export" => Icons.Save,
        "trash" or "delete" => Icons.Delete,
        "settings" or "options" => Icons.Options,
        "code" => Icons.Code,
        "pdf" => Icons.FilePdf,
        "table" => Icons.Table,
        "video" => Icons.VideoClip,
        "audio" => Icons.Music,
        "compress" or "zip" => Icons.Compress,
        "columns" => Icons.Columns,
        "plugin" or "puzzle" => Icons.PuzzlePiece,
        "apps" => Icons.Apps,
        _ => Icons.PuzzlePiece
    };
}
