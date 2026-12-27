using System.Text.Json;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;

namespace Reeve.Plugins.ZWave.Tests;

internal static class TestFrames
{
    public static DiscoveredDeviceMessage Discovered(int node, IReadOnlyList<ZwaveNodeValueDescriptor> values) => new(
        ExternalId: $"adapter:{node}", Vendor: "Test", ProductId: null, Model: null, FriendlyName: $"Node {node}", Capabilities: null,
        Metadata: new Dictionary<string, object> { [ZWaveDiscoveryMetadataKeys.Values] = JsonSerializer.Serialize(values) });

    public static DeviceStateMessage State(
        int node, int commandClass, string commandClassName, string property, string? propertyKey, object value, string? propertyKeyName = null,
        int endpoint = 0, string? unit = null)
    {
        var telemetry = new Dictionary<string, object>
        {
            ["commandClass"] = commandClass, ["commandClassName"] = commandClassName, ["property"] = property, ["endpoint"] = endpoint, ["value"] = value,
        };
        if (unit is not null) telemetry["unit"] = unit;
        if (propertyKey is not null)
        {
            telemetry["propertyKey"] = propertyKey;
            telemetry["propertyKeyName"] = propertyKeyName ?? propertyKey;
        }
        return new DeviceStateMessage($"adapter:{node}", telemetry, Timestamp: DateTimeOffset.UtcNow, SequenceNumber: 1);
    }
}
