using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Adapters.ZWave.Contracts;

namespace Reeve.Adapters.ZWave;

internal sealed record HealthStatusResponse([property: JsonPropertyName("status")] string Status);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ZwaveCommandEnvelope))]
[JsonSerializable(typeof(ZwaveControlCommand))]
[JsonSerializable(typeof(ZwaveInclusionStatus))]
[JsonSerializable(typeof(ZwaveDiscoveryEnvelope))]
[JsonSerializable(typeof(List<ZwaveNodeValueDescriptor>))]
[JsonSerializable(typeof(HealthStatusResponse))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class ZWaveAdapterJson : JsonSerializerContext
{
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(SetApiSchemaArgs))]
[JsonSerializable(typeof(StartListeningArgs))]
[JsonSerializable(typeof(NodeSetValueArgs))]
[JsonSerializable(typeof(NodeRefreshInfoArgs))]
[JsonSerializable(typeof(BeginInclusionArgs))]
[JsonSerializable(typeof(GrantSecurityClassesArgs))]
[JsonSerializable(typeof(ValidateDskAndEnterPinArgs))]
[JsonSerializable(typeof(ZwaveJsResultEnvelope))]
[JsonSerializable(typeof(ZwaveJsEventEnvelope))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(float))]
[JsonSerializable(typeof(decimal))]
[JsonSerializable(typeof(DateTime))]
[JsonSerializable(typeof(DateTimeOffset))]
[JsonSerializable(typeof(Guid))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(double[]))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(List<object>))]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
internal sealed partial class ZwaveJsJson : JsonSerializerContext
{
}
