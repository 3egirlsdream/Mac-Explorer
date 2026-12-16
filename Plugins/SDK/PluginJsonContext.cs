using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacExplorer.PluginSdk;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    Converters = [typeof(PluginManifestJsonConverter)])]
[JsonSerializable(typeof(Dictionary<string, PluginTrial>))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(ConversionDialogPayload))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(PluginAccessRequest))]
[JsonSerializable(typeof(PluginAccessResult))]
[JsonSerializable(typeof(PluginFormSchema))]
[JsonSerializable(typeof(PluginFormSection))]
[JsonSerializable(typeof(PluginFormField))]
[JsonSerializable(typeof(PluginSelectOption))]
[JsonSerializable(typeof(PluginPanelSchema))]
[JsonSerializable(typeof(PluginPanelPane))]
[JsonSerializable(typeof(PluginPanelCard))]
[JsonSerializable(typeof(PluginUiAction))]
[JsonSerializable(typeof(PluginPanelActionRequest))]
[JsonSerializable(typeof(PluginResultViewSchema))]
[JsonSerializable(typeof(PluginResultItem))]
[JsonSerializable(typeof(PluginLimits))]
[JsonSerializable(typeof(WasmPathMount))]
[JsonSerializable(typeof(WasmWorkerInitRequest))]
[JsonSerializable(typeof(WasmInvokeRequest))]
[JsonSerializable(typeof(HostCallRequest))]
[JsonSerializable(typeof(HostCallResponse))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(PluginInitialization))]
[JsonSerializable(typeof(PluginInteractionRequest))]
[JsonSerializable(typeof(PluginInteractionResult))]
[JsonSerializable(typeof(PluginInvocation))]
[JsonSerializable(typeof(PluginManifest))]
[JsonSerializable(typeof(PluginPreparation))]
[JsonSerializable(typeof(PluginProgress))]
[JsonSerializable(typeof(PluginResult))]
[JsonSerializable(typeof(PluginRpcMessage))]
public sealed partial class PluginJsonContext : JsonSerializerContext;

public sealed record PluginInitialization(int ApiVersion, int ProcessId);
