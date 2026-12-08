using System.Text.Json;
using System.Text.Json.Serialization;

namespace MacExplorer.Services.Impl;

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LocalSendService.PeerInfo))]
[JsonSerializable(typeof(LocalSendService.PrepareRequest))]
[JsonSerializable(typeof(LocalSendService.PrepareResponse))]
internal sealed partial class LocalSendJsonContext : JsonSerializerContext;
