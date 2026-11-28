using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.ZWave;

public sealed partial class ZWavePlugin : IAdapterObservationConsumer, IAdapterObservationCheckpointSource
{
    private const int ObservationCheckpointSchemaVersion = 1;
    private const string ObservedSnapshotKind = "snapshot";

    private readonly object _observationGate = new();
    private bool _observationIncomplete;
    private int _observationIncompleteEpoch;

    public IReadOnlySet<string> ObservedDataKinds { get; } = FrozenSet<string>.Empty;

    public ObservedTelemetry ObservedTelemetry => ObservedTelemetry.Discovered | ObservedTelemetry.Snapshot;

    public ValueTask ObserveAsync(AdapterObservation observation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(observation);
        switch (observation.FrameKind)
        {
            case SessionDataKinds.Discovered:
                ObserveDiscovered(Bind(observation.PayloadJson, ZWaveObservationJson.Default.DiscoveredDeviceMessage), observation.ReceivedAtUtc);
                break;
            case ObservedSnapshotKind:
                foreach (var device in Bind(observation.PayloadJson, ZWaveObservationJson.Default.SnapshotPayload).Devices)
                {
                    ObserveDiscovered(device, observation.ReceivedAtUtc);
                }
                break;
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask OnObservationGapAsync(AdapterObservationGap gap, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gap);
        lock (_observationGate)
        {
            _observationIncomplete = true;
            _observationIncompleteEpoch++;
        }
        _logger.LogWarning(
            "[ZWave:{InstanceId}] observations of workload instance {WorkloadInstanceId} may be missing ({Reason}); " +
            "this replica claims no complete view until it is given one", _instanceId, gap.Instance.InstanceId, gap.Reason);
        return ValueTask.CompletedTask;
    }

    public ValueTask<AdapterObservationCheckpoint?> CreateCheckpointAsync(WorkloadInstanceRef instance, CancellationToken ct)
    {
        bool incomplete;
        lock (_observationGate) incomplete = _observationIncomplete;

        if (_deviceRegistry.IsEmpty)
        {
            return ValueTask.FromResult<AdapterObservationCheckpoint?>(null);
        }

        var state = new ZWaveObservationCheckpoint
        {
            SchemaVersion = ObservationCheckpointSchemaVersion,
            Devices = _deviceRegistry.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal),
        };
        var json = JsonSerializer.Serialize(state, ZWaveObservationJson.Default.ZWaveObservationCheckpoint);
        return ValueTask.FromResult<AdapterObservationCheckpoint?>(new AdapterObservationCheckpoint(json, !incomplete));
    }

    public ValueTask RestoreCheckpointAsync(WorkloadInstanceRef instance, string checkpointJson, CancellationToken ct)
    {
        var state = JsonSerializer.Deserialize(checkpointJson, ZWaveObservationJson.Default.ZWaveObservationCheckpoint)
                    ?? throw new JsonException("The observation checkpoint was empty.");
        if (state.SchemaVersion != ObservationCheckpointSchemaVersion)
        {
            throw new JsonException($"Unsupported observation checkpoint schema {state.SchemaVersion}.");
        }

        int epoch;
        lock (_observationGate)
        {
            _observationIncomplete = true;
            epoch = _observationIncompleteEpoch;
        }

        foreach (var (sourceId, device) in state.Devices) _deviceRegistry[sourceId] = device;
        foreach (var sourceId in _deviceRegistry.Keys.Where(sourceId => !state.Devices.ContainsKey(sourceId)).ToList())
        {
            _deviceRegistry.TryRemove(sourceId, out _);
        }
        foreach (var nodeId in _knownNodes.Keys.Where(nodeId => !_deviceRegistry.ContainsKey(BuildSourceId(nodeId))).ToList())
        {
            _knownNodes.TryRemove(nodeId, out _);
        }
        foreach (var sourceId in _reportedState.Keys.Where(sourceId => !_deviceRegistry.ContainsKey(sourceId)).ToList())
        {
            _reportedState.TryRemove(sourceId, out _);
        }

        lock (_observationGate)
        {
            if (_observationIncompleteEpoch == epoch) _observationIncomplete = false;
        }

        return ValueTask.CompletedTask;
    }

    private void ObserveDiscovered(DiscoveredDeviceMessage message, DateTimeOffset receivedAtUtc)
    {
        ExpireSettledRedescribes(exceptNodeId: null);
        if (ToDiscoveryEnvelope(message, receivedAtUtc) is { } envelope)
        {
            ApplyDiscovery(envelope);
        }
    }

    private static T Bind<T>(string payloadJson, JsonTypeInfo<T> typeInfo) =>
        JsonSerializer.Deserialize(payloadJson, typeInfo)
        ?? throw new JsonException($"An observed frame carried no {typeof(T).Name}.");
}

internal sealed class ZWaveObservationCheckpoint
{
    public int SchemaVersion { get; set; }
    public Dictionary<string, TypedDiscoveredDevice> Devices { get; set; } = new(StringComparer.Ordinal);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(DiscoveredDeviceMessage))]
[JsonSerializable(typeof(SnapshotPayload))]
[JsonSerializable(typeof(ZWaveObservationCheckpoint))]
internal sealed partial class ZWaveObservationJson : JsonSerializerContext;
