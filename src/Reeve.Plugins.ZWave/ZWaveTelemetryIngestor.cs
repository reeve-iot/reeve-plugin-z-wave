using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ZWave;

public sealed partial class ZWavePlugin
{
    private static readonly string[] RawNodeValuesMetadataKeys =
        { ZWaveDiscoveryMetadataKeys.Values, "__values" };

    private readonly ConcurrentDictionary<Guid, byte> _degradedDiscoveryFidelityWarned = new();

    public Task IngestDeviceStateAsync(DeviceStateMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (ReadFlag(message, ZWaveStateTelemetryKeys.ControllerReady) is { } controllerReady)
        {
            return ProcessControllerReportAsync(new ControllerReport(controllerReady,
                message.Telemetry.TryGetValue(ZWaveStateTelemetryKeys.ControllerError, out var error) ? error?.ToString() : null));
        }

        if (!TryParseSourceId(message.ExternalId, out var nodeId))
        {
            _logger.LogDebug(
                "[ZWave:{InstanceId}] session-plane state frame ExternalId is not a Z-Wave natural key; skipping.",
                _instanceId);
            return Task.CompletedTask;
        }

        if (message.Telemetry?.ContainsKey(ZWaveStateTelemetryKeys.NodeRemoved) == true)
        {
            return ProcessNodeRemovedAsync(nodeId);
        }

        if (ReadFlag(message, ZWaveStateTelemetryKeys.NodeReachable) is { } reachable)
        {
            return _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(BuildSourceId(nodeId), reachable, CancellationToken.None);
        }

        var telemetryJson = JsonSerializer.Serialize(message.Telemetry!, ZWavePluginJson.Default.IDictionaryStringObject);
        var partial = JsonSerializer.Deserialize(telemetryJson, ZWavePluginJson.CaseInsensitive.ZwaveValueUpdateEnvelope);
        if (partial is null)
        {
            _logger.LogDebug("[ZWave:{InstanceId}] session-plane state telemetry was empty/unparseable; skipping.", _instanceId);
            return Task.CompletedTask;
        }

        var envelope = partial with
        {
            AdapterInstanceId = _adapterInstanceId,
            NodeId = nodeId,
            Timestamp = message.Timestamp ?? partial.Timestamp,
            SequenceNumber = message.SequenceNumber ?? partial.SequenceNumber,
        };

        return ProcessValueUpdateAsync(JsonSerializer.Serialize(envelope, ZWavePluginJson.Default.ZwaveValueUpdateEnvelope));
    }

    private static bool? ReadFlag(DeviceStateMessage message, string key) =>
        message.Telemetry is not null && message.Telemetry.TryGetValue(key, out var value)
            ? value switch
            {
                bool flag => flag,
                JsonElement { ValueKind: JsonValueKind.True } => true,
                JsonElement { ValueKind: JsonValueKind.False } => false,
                _ => null,
            }
            : null;

    public Task IngestDiscoveredDeviceAsync(DiscoveredDeviceMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (ToDiscoveryEnvelope(message, DateTimeOffset.UtcNow) is not { } envelope)
        {
            return Task.CompletedTask;
        }

        return ProcessDiscoveryAsync(envelope);
    }

    private ZwaveDiscoveryEnvelope? ToDiscoveryEnvelope(DiscoveredDeviceMessage message, DateTimeOffset timestamp)
    {
        if (!TryResolveNodeId(message, out var nodeId))
        {
            _logger.LogDebug(
                "[ZWave:{InstanceId}] session-plane discovery frame carried no resolvable Z-Wave node id; skipping.",
                _instanceId);
            return null;
        }

        var values = TryExtractNodeValues(message);
        if (values is null)
        {
            SignalDegradedDiscoveryFidelity();
        }

        return new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: _adapterInstanceId,
            NodeId: nodeId,
            EventKind: "node-added",
            Manufacturer: string.IsNullOrWhiteSpace(message.Vendor) ? null : message.Vendor,
            Label: message.Model,
            ProductId: message.ProductId,
            ProductType: MetadataString(message, ZWaveDiscoveryMetadataKeys.ProductType),
            DeviceClass: MetadataString(message, ZWaveDiscoveryMetadataKeys.DeviceClass),
            Values: values,
            Timestamp: timestamp);
    }

    private bool TryResolveNodeId(DiscoveredDeviceMessage message, out int nodeId)
    {
        if (TryParseSourceId(message.ExternalId, out nodeId))
        {
            return true;
        }

        if (message.Metadata is not null
            && message.Metadata.TryGetValue(ZWaveDiscoveryMetadataKeys.NodeId, out var raw)
            && TryReadInt(raw, out nodeId))
        {
            return true;
        }

        nodeId = 0;
        return false;
    }

    private static IReadOnlyList<ZwaveNodeValueDescriptor>? TryExtractNodeValues(DiscoveredDeviceMessage message)
    {
        if (message.Metadata is null || message.Metadata.Count == 0)
        {
            return null;
        }

        foreach (var key in RawNodeValuesMetadataKeys)
        {
            if (message.Metadata.TryGetValue(key, out var value) && value is not null
                && TryParseDescriptorArray(value) is { } list)
            {
                return list;
            }
        }

        return null;
    }

    private static List<ZwaveNodeValueDescriptor>? TryParseDescriptorArray(object value)
    {
        try
        {
            var candidate = value switch
            {
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } je => je.GetString() ?? string.Empty,
                JsonElement je => je.GetRawText(),
                System.Text.Json.Nodes.JsonNode node => node.ToJsonString(),
                _ => JsonSerializer.Serialize(value, ZWavePluginJson.Default.Object),
            };

            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            return JsonSerializer.Deserialize(candidate, ZWavePluginJson.Default.ListZwaveNodeValueDescriptor);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? MetadataString(DiscoveredDeviceMessage message, string key)
    {
        if (message.Metadata is null || !message.Metadata.TryGetValue(key, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } je => je.GetString(),
            JsonElement je => je.ToString(),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture),
        };
    }

    private static bool TryReadInt(object value, out int result)
    {
        switch (value)
        {
            case int i:
                result = i;
                return true;
            case long l:
                result = (int)l;
                return true;
            case JsonElement { ValueKind: JsonValueKind.Number } je when je.TryGetInt32(out result):
                return true;
            case string s when int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out result):
                return true;
            case JsonElement { ValueKind: JsonValueKind.String } je when int.TryParse(je.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result):
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private void SignalDegradedDiscoveryFidelity()
    {
        if (_degradedDiscoveryFidelityWarned.TryAdd(_instanceId, 0))
        {
            _logger.LogDebug(
                "[ZWave:{InstanceId}] discovery fidelity degraded: a session-plane discovery frame carried no "
                + "Z-Wave node value descriptors in Metadata['{Key}'], so the device was classified from the typed "
                + "scalar fields only (lower fidelity, e.g. DiscoveredUnknownDevice) and its state will take the "
                + "raw path. Suppressing further such signals for this instance.",
                _instanceId, ZWaveDiscoveryMetadataKeys.Values);
        }
    }
}
