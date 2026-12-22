using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacExplorer.PluginSdk;

public static class PluginProtocol
{
    public const int ApiVersion = 4;
    public const int A2UiVersion = 2;
    public const int MinWasmApiVersion = 3;
    public static JsonSerializerOptions Json => PluginJsonContext.Default.Options;

}

public sealed record PluginManifest
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "";
    public int ApiVersion { get; init; }
    public string Entry { get; init; } = "";
    public string Runtime { get; init; } = "";
    public string Icon { get; init; } = "convert";
    public string IconFile { get; init; } = "";
    public string Description { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Category { get; init; } = "";
    public string[] Tags { get; init; } = [];
    public string Homepage { get; init; } = "";
    public string Repository { get; init; } = "";
    public string Changelog { get; init; } = "";
    public string Developer { get; init; } = "";
    public string Platform { get; init; } = "osx";
    public string Architecture { get; init; } = "arm64";
    public bool Paid { get; init; }
    public int TrialDays { get; init; }
    public bool HasUserInterface { get; init; }
    public string[] Permissions { get; init; } = [];
    public string[] AllowedCommands { get; init; } = [];
    public PluginLimits? Limits { get; init; }
    public PluginFormSchema? SettingsSchema { get; init; }
    public PluginContributions? Contributions { get; init; }
    public PluginCommand[] Commands { get; init; } = [];
}

public sealed record PluginCommand
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Icon { get; init; } = "convert";
    public PluginMatch Match { get; init; } = new();
}

public sealed record PluginMatch
{
    public string Target { get; init; } = "files";
    public bool AnyFile { get; init; }
    public string[] Extensions { get; init; } = [];
    public string[] FileNames { get; init; } = [];
    public bool TextFiles { get; init; }
    public int MinSelection { get; init; } = 1;
    public int MaxSelection { get; init; } = 1;

    public bool Matches(IReadOnlyList<PluginFile> files)
        => files.Count >= MinSelection && files.Count <= MaxSelection && files.All(MatchesEntry);

    private bool MatchesEntry(PluginFile file)
    {
        if (file.Source != "local" || !Path.IsPathFullyQualified(file.Path)) return false;
        var target = string.IsNullOrEmpty(Target) ? "files" : Target;
        if (file.IsDirectory)
        {
            if (!string.Equals(target, "directories", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(target, "any", StringComparison.OrdinalIgnoreCase))
                return false;
            return FileNames.Length == 0 || FileNames.Contains(Path.GetFileName(file.Path), StringComparer.OrdinalIgnoreCase);
        }

        if (string.Equals(target, "directories", StringComparison.OrdinalIgnoreCase)) return false;
        if (AnyFile) return true;
        if (string.Equals(target, "any", StringComparison.OrdinalIgnoreCase) &&
            Extensions.Length == 0 && FileNames.Length == 0 && !TextFiles)
            return true;
        return Extensions.Contains(Path.GetExtension(file.Path), StringComparer.OrdinalIgnoreCase) ||
               FileNames.Contains(Path.GetFileName(file.Path), StringComparer.OrdinalIgnoreCase) ||
               (TextFiles && Services.TextFileTypes.IsText(file.Path));
    }
}

public sealed record PluginFile(string Path, string Source = "local", bool IsDirectory = false)
{
    /// <summary>Additive wire field preserving original file/folder name when mapped to virtual sandbox paths (HOST-BUG-03).</summary>
    public string? FileName { get; init; }
    /// <summary>Additive wire field carrying the guest virtual mount path (e.g. /in/0/photo.jpg).</summary>
    public string? VirtualPath { get; init; }
}
public sealed record PluginInvocation(string InvocationId, string CommandId, PluginFile[] Files,
    string WorkDirectory, Dictionary<string, JsonElement>? Parameters = null)
{
    // Additive wire field: preserve the API v1 constructor and Deconstruct signatures.
    public string Culture { get; init; } = "zh-CN";

    [JsonConstructor]
    internal PluginInvocation(string invocationId, string commandId, PluginFile[] files, string workDirectory,
        Dictionary<string, JsonElement>? parameters, string culture = "zh-CN")
        : this(invocationId, commandId, files, workDirectory, parameters) => Culture = culture;
}
public sealed record PluginConfiguration(string Kind, string Title, int Width, int Height, string Format)
{
    public JsonElement? Options { get; init; }
}
public sealed record ConversionDialogPayload
{
    public string Category { get; init; } = "";
    public string[] AvailableFormats { get; init; } = [];
    public string DefaultFormat { get; init; } = "";
    public string[] FileNames { get; init; } = [];
    public string[] FilePaths { get; init; } = [];
    public int? ImageWidth { get; init; }
    public int? ImageHeight { get; init; }
    public bool CanReorder { get; init; }
    public bool DefaultSubfolder { get; init; }
}
public sealed record PluginPreparation(PluginConfiguration? Configuration = null)
{
    public PluginFormSchema? Form { get; init; }
    public PluginPanelSchema? Panel { get; init; }
    public PluginSurfaceSchema? Surface { get; init; }
    public PluginSurfaceV2Schema? SurfaceV2 { get; init; }
}
public sealed record PluginOutput(string Path, string SuggestedName)
{
    /// <summary>输出对应的输入文件；一次处理多个文件时必须为每个输出指定。</summary>
    public string? SourcePath { get; init; }
    /// <summary>可选单层输出子目录名称（由提交器校验安全性并自动去重）。</summary>
    public string? Subdirectory { get; init; }
}
public sealed record PluginResult(PluginOutput[] Outputs, string[] Warnings)
{
    public string[] ModifiedPaths { get; init; } = [];
    public string? ClipboardText { get; init; }
    public string? Notification { get; init; }
    public PluginResultViewSchema? ResultView { get; init; }
}
public sealed record PluginProgress(string Message, double? Percent = null)
{
    /// <summary>设为 true 时，应用会把本次任务显示在后台任务面板；插件不设置则只显示状态栏文字。</summary>
    public bool ShowInTaskPanel { get; init; }
    /// <summary>后台任务标题；仅在任务首次创建时生效，省略时使用命令标题。</summary>
    public string? TaskTitle { get; init; }
}

public interface IFileActionPlugin
{
    Task<PluginPreparation> PrepareAsync(PluginInvocation invocation, CancellationToken cancellationToken);
    Task<PluginResult> ExecuteAsync(PluginInvocation invocation, IProgress<PluginProgress> progress,
        CancellationToken cancellationToken);
}

public sealed record PluginRpcError(int Code, string Message, string? Data = null);
public sealed record PluginRpcMessage
{
    public PluginRpcMessage() { }

    [JsonConstructor]
    internal PluginRpcMessage(string jsonrpc = "2.0") => Jsonrpc = jsonrpc;

    public string Jsonrpc { get; init; } = "2.0";
    public int? Id { get; init; }
    public string? Method { get; init; }
    public JsonElement? Params { get; init; }
    public JsonElement? Result { get; init; }
    public PluginRpcError? Error { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<PluginAccessStatus>))]
public enum PluginAccessStatus { Allowed, LoginRequired, PurchaseRequired, TrialAvailable, TrialExpired, Failed }
public sealed record PluginTrial(DateTimeOffset? StartedAt = null, DateTimeOffset? ExpiresAt = null, DateTimeOffset? CheckedAt = null)
{
    public bool Active => ExpiresAt is { } end && CheckedAt is { } now && now < end;
}
public sealed record PluginAccessRequest(PluginInvocation Invocation, PluginTrial Trial);
public sealed record PluginAccessResult(PluginAccessStatus Status, string Message = "");
public sealed record PluginInteractionRequest(PluginAccessRequest Access, string Purpose);
public sealed record PluginInteractionResult(bool Completed);
public interface IPluginAccessProvider
{
    Task<PluginAccessResult> CheckAccessAsync(PluginAccessRequest request, CancellationToken cancellationToken);
    Task<PluginInteractionResult> ShowAccountAsync(PluginInteractionRequest request, CancellationToken cancellationToken);
}
