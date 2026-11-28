using System.Text.Json;
using System.Text.Json.Serialization;
using Reeve.Adapters.ZWave.Contracts;

namespace Reeve.Plugins.ZWave;

internal sealed record ZwaveRawValueChange(
    [property: JsonPropertyName("rawCommandClass")] string RawCommandClass,
    string Property,
    string? PropertyKey,
    object? Value);

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(ZwaveValueUpdateEnvelope))]
[JsonSerializable(typeof(ZwaveDiscoveryEnvelope))]
[JsonSerializable(typeof(ZwaveCommandEnvelope))]
[JsonSerializable(typeof(ZwaveControlCommand))]
[JsonSerializable(typeof(ZwaveInclusionStatus))]
[JsonSerializable(typeof(List<ZwaveNodeValueDescriptor>))]
[JsonSerializable(typeof(ZwaveRawValueChange))]
[JsonSerializable(typeof(IDictionary<string, object?>))]
[JsonSerializable(typeof(IReadOnlyDictionary<string, object?>))]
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
internal sealed partial class ZWavePluginJson : JsonSerializerContext
{
    public static ZWavePluginJson CaseInsensitive { get; } = new(new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
}
