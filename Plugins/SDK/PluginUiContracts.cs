using System.Text.Json;

namespace MacExplorer.PluginSdk;

public static class PluginPermissions
{
    public const string FilesRead = "files:read";
    public const string FilesWriteOutput = "files:write-output";
    public const string FilesModifyInPlace = "files:modify-in-place";
    public const string Storage = "storage";
    public const string Secrets = "secrets";
    public const string Clipboard = "clipboard";
    public const string Network = "network";
    public const string ToolsHash = "tools:hash";
    public const string ToolsZip = "tools:zip";
    public const string ToolsImage = "tools:image";
    public const string ToolsPdf = "tools:pdf";
    public const string ToolsDocument = "tools:document";
    public const string ToolsMedia = "tools:media";
    public const string ToolsCanvas = "tools:canvas";
    public const string ProcessExec = "process:exec";
    public const string WorkspacePick = "workspace:pick";
    public const string HostNavigation = "host:navigation";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        FilesRead, FilesWriteOutput, FilesModifyInPlace,
        Storage, Secrets, Clipboard, Network,
        ToolsHash, ToolsZip, ToolsImage, ToolsPdf, ToolsDocument, ToolsMedia, ToolsCanvas,
        ProcessExec, WorkspacePick, HostNavigation
    };

    /// <summary>Generic shell / privilege-escalation binaries forbidden from process:exec whitelists.</summary>
    public static readonly IReadOnlySet<string> ForbiddenExecutables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "csh", "tcsh", "ksh", "fish",
        "osascript", "sudo", "su", "doas", "launchctl", "dscl", "security",
        "env", "xargs", "nohup", "open"
    };
}

public sealed record PluginLimits
{
    public int MaxMemoryMb { get; init; } = 256;
    public int MaxDataMb { get; init; } = 500;
    public int? MaxPreviewFileMb { get; init; }
}

public sealed record PluginSelectOption
{
    public string Value { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Description { get; init; }
}

public sealed record PluginFormField
{
    public string Id { get; init; } = "";
    public string Type { get; init; } = "text";
    public string Label { get; init; } = "";
    public string? Description { get; init; }
    public string? Placeholder { get; init; }
    public bool Required { get; init; }
    public bool Secret { get; init; }
    public bool ReadOnly { get; init; }
    public JsonElement? Default { get; init; }
    public double? Min { get; init; }
    public double? Max { get; init; }
    public double? Step { get; init; }
    public string? Suffix { get; init; }
    public string? AspectRatioGroup { get; init; }
    public PluginSelectOption[]? Options { get; init; }
}

public sealed record PluginFormSection
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    public PluginFormField[] Fields { get; init; } = [];
}

public sealed record PluginFormSchema
{
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string? SubmitLabel { get; init; }
    public string? CancelLabel { get; init; }
    public PluginFormSection[] Sections { get; init; } = [];
    public PluginFormField[] Fields { get; init; } = [];
    public Dictionary<string, JsonElement>? InitialValues { get; init; }
}

public sealed record PluginUiAction
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string Style { get; init; } = "secondary";
    public bool Enabled { get; init; } = true;
    public Dictionary<string, JsonElement>? Payload { get; init; }
}

public sealed record PluginPanelCard
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string? Badge { get; init; }
    public string? ImagePath { get; init; }
    public PluginUiAction? PrimaryAction { get; init; }
    public PluginUiAction? SecondaryAction { get; init; }
}

public sealed record PluginPanelPane
{
    public string Title { get; init; } = "";
    public string? SearchPlaceholder { get; init; }
    public string? SearchQuery { get; init; }
    public string? SearchActionId { get; init; }
    public string? EmptyText { get; init; }
    public PluginPanelCard[] Items { get; init; } = [];
    public PluginUiAction? FooterAction { get; init; }
}

public sealed record PluginPanelSchema
{
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public int Width { get; init; } = 900;
    public int Height { get; init; } = 620;
    public PluginUiAction[] HeaderActions { get; init; } = [];
    public PluginPanelPane? LeftPane { get; init; }
    public PluginPanelPane? RightPane { get; init; }
    public string? StatusText { get; init; }
    public string? FooterHint { get; init; }
    public bool Completed { get; init; }
    public PluginResult? Result { get; init; }
    public PluginFormSchema? FormModal { get; init; }
    public string? FormModalSubmitActionId { get; init; }
}

public sealed record PluginPanelActionRequest
{
    public PluginInvocation Invocation { get; init; } = new("", "", [], "");
    public string ActionId { get; init; } = "";
    public Dictionary<string, JsonElement>? Payload { get; init; }
    public string? SearchQuery { get; init; }
    public Dictionary<string, JsonElement>? FormValues { get; init; }
}

public sealed record PluginResultItem
{
    public string Label { get; init; } = "";
    public string Value { get; init; } = "";
    public bool Copyable { get; init; } = true;
}

public sealed record PluginResultViewSchema
{
    public string Title { get; init; } = "";
    public string? Summary { get; init; }
    public PluginResultItem[] Items { get; init; } = [];
    public string? CopyAllText { get; init; }
    public string? OpenUrl { get; init; }
    public string? OpenUrlLabel { get; init; }
}

public sealed record WasmPathMount(string VirtualPath, string HostPath, bool ReadOnly);

public sealed record WasmWorkerInitRequest(
    string PluginId,
    string WasmPath,
    string WorkDirectory,
    string DataDirectory,
    WasmPathMount[] InputMounts,
    int MaxMemoryMb,
    string[] Permissions);

public sealed record WasmInvokeRequest(string Action, JsonElement Payload);

public sealed record HostCallRequest(string Op, JsonElement Payload);

public sealed record HostCallResponse(bool Ok, JsonElement? Result = null, string? Error = null);
