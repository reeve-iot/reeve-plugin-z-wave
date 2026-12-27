using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Reeve.Adapters.ZWave;

public static class ZwaveJsProtocol
{
    public const int SchemaVersion = 35;
    public const string CommandType = "command";
    public const string EventType = "event";
    public const string ResultType = "result";

    public static JsonSerializerOptions JsonOptions => ZwaveJsJson.Default.Options;
}

public sealed record ZwaveJsCommandEnvelope(
    string MessageId,
    string Command,
    [property: JsonExtensionData] IDictionary<string, JsonNode?> Extras)
{
    [JsonPropertyName("type")]
    public string Type => ZwaveJsProtocol.CommandType;

    public static ZwaveJsCommandEnvelope Create(string messageId, string command, Action<IDictionary<string, JsonNode?>>? configure = null)
    {
        var extras = new Dictionary<string, JsonNode?>();
        configure?.Invoke(extras);
        return new ZwaveJsCommandEnvelope(messageId, command, extras);
    }
}

public sealed record SetApiSchemaArgs(int SchemaVersion);

public sealed record StartListeningArgs();

public sealed record NodeSetValueArgs(
    int NodeId,
    NodeValueId ValueId,
    object? Value);

internal static class ZwaveJsSetValueStatus
{
    public static string? RefusalOf(ZwaveJsResultEnvelope result)
    {
        if ((result.Result as JsonObject)?["result"] is not JsonObject outcome
            || outcome["status"] is not JsonValue status || !status.TryGetValue<int>(out var code)) return null;

        var refusal = code switch
        {
            0 => "the device does not support it",
            2 => "the device or the controller failed the command",
            3 => "the endpoint does not exist",
            4 => "zwave-js cannot set this value",
            5 => "the value is invalid",
            _ => null,
        };
        return refusal is not null && outcome["message"] is JsonValue message && message.TryGetValue<string>(out var detail)
            ? $"{refusal} ({detail})"
            : refusal;
    }
}

public sealed record NodeRefreshInfoArgs(int NodeId);

public sealed record NodeValueId(
    int CommandClass,
    string Property,
    int? Endpoint = null,
    [property: JsonConverter(typeof(ZwaveJsPropertyKeyConverter))] string? PropertyKey = null);

internal sealed class ZwaveJsPropertyKeyConverter : JsonConverter<string?>
{
    public override bool HandleNull => false;

    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt64(out var number)
                ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => reader.GetString(),
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var number)
            && number.ToString(System.Globalization.CultureInfo.InvariantCulture) == value)
        {
            writer.WriteNumberValue(number);
            return;
        }
        writer.WriteStringValue(value);
    }
}

public sealed record BeginInclusionArgs(InclusionOptions Options);

public sealed record InclusionOptions(int Strategy);

public static class ZwaveJsInclusionStrategies
{
    public const int Default = 0;
    public const int SmartStart = 1;
    public const int Insecure = 2;
    public const int SecurityS0 = 3;
    public const int SecurityS2 = 4;
}

public sealed record GrantSecurityClassesArgs(InclusionGrant InclusionGrant);

public sealed record InclusionGrant(IReadOnlyList<int> SecurityClasses, bool ClientSideAuth);

public sealed record ValidateDskAndEnterPinArgs(string Pin);

public sealed record ZwaveJsInclusionEvent(
    string Name,
    IReadOnlyList<int>? RequestedSecurityClasses = null,
    bool? ClientSideAuth = null,
    string? Dsk = null,
    int? NodeId = null,
    bool? LowSecurity = null);

public sealed record ZwaveJsResultEnvelope(
    string MessageId,
    bool Success,
    JsonNode? Result,
    string? ErrorCode,
    string? Message);

public sealed record ZwaveJsEventEnvelope(string EventName, JsonNode? Event);

public sealed record NodeValueUpdatedEvent(
    int NodeId,
    NodeValueDescriptor Args,
    bool IsMomentary = false);

public sealed record NodeValueDescriptor(
    int CommandClass,
    string CommandClassName,
    string Property,
    string? PropertyKey,
    int? Endpoint,
    object? NewValue,
    object? PrevValue,
    string? PropertyKeyName = null);

public sealed record NodeAddedEvent(int NodeId, NodeInfo Node, bool IsInclusion = true);

public sealed record NodeInfo(
    int NodeId,
    string? Manufacturer,
    string? Label,
    string? ProductId,
    string? ProductType,
    string? DeviceClass,
    IReadOnlyList<NodeValueInfo>? Values,
    bool IsDead = false,
    bool AwaitsContact = false);

public sealed record NodeValueUnitEvent(
    int NodeId,
    int CommandClass,
    string Property,
    string? PropertyKey,
    int? Endpoint,
    string? Unit);

public sealed record NodeValueInfo(
    int CommandClass,
    string CommandClassName,
    string Property,
    string? PropertyKey,
    int? Endpoint,
    string? Label,
    string? Unit,
    bool Writeable,
    object? Value,
    string? PropertyKeyName = null,
    string? EndpointLabel = null);
