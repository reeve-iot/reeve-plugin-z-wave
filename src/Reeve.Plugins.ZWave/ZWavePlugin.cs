using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Diagnostics;

namespace Reeve.Plugins.ZWave;

public sealed partial class ZWavePlugin : IInputPlugin, IPluginDiagnostics, IAdapterTelemetryIngestor
{
    public const string AdapterWorkloadId = "zwave-adapter";

    internal static readonly TimeSpan AdapterReplyTimeout = TimeSpan.FromSeconds(20);

    private readonly Guid _instanceId;
    private readonly string _adapterInstanceId;
    private readonly IPluginHostServices _hostServices;
    private readonly ILogger _logger;

    private readonly IWorkloadCommandSender? _commandSender;

    private readonly ConcurrentDictionary<string, TypedDiscoveredDevice> _deviceRegistry = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, ZwaveDiscoveryEnvelope> _knownNodes = new();
    private readonly ConcurrentDictionary<int, byte> _deadNodes = new();
    private readonly object _discoveryGate = new();
    private readonly ConcurrentDictionary<int, PendingRedescribe> _pendingRedescribes = new();
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, object?>> _reportedState = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(int NodeId, int CommandClass), byte> _unmappedCommandClassesWarned = new();

    private volatile ControllerReport? _controller;

    public ZWavePlugin(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices)
    {
        _instanceId = instanceId;
        _hostServices = hostServices;
        _logger = hostServices.Logger;

        _adapterInstanceId = config.TryGetValue("AdapterInstanceId", out var aid) && !string.IsNullOrWhiteSpace(aid) ? aid : "default";
        if (_adapterInstanceId.Contains(':'))
        {
            throw new ArgumentException("AdapterInstanceId must not contain ':'; device ids are '<AdapterInstanceId>:<node id>'.", nameof(config));
        }

        _commandSender = hostServices.TryGet<IWorkloadCommandSender>();
        if (_commandSender is null)
        {
            _logger.LogWarning(
                "[ZWave:{InstanceId}] the workloads.command facade is not available (permission not granted); " +
                "device + pairing commands cannot reach the Z-Wave sidecar until it is granted.", _instanceId);
        }
    }

    public string AdapterInstanceId => _adapterInstanceId;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        StartWatchingSession();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopWatchingSessionAsync();

    public Task TriggerResyncAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, string commandName, string payloadJson, CancellationToken cancellationToken)
    {
        if (!TryParseSourceId(deviceSourceId, out var nodeId))
        {
            throw new ArgumentException($"deviceSourceId '{deviceSourceId}' is not a Z-Wave natural key", nameof(deviceSourceId));
        }

        object? value = null;
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            value = doc.RootElement.TryGetProperty(commandName, out var prop)
                ? UnboxJson(prop)
                : UnboxJson(doc.RootElement);
        }
        catch (JsonException)
        {
            value = payloadJson;
        }

        var envelope = ZWaveCommandClassMapper.TryBuildCommand(_adapterInstanceId, nodeId, commandName, value);
        if (envelope is null)
        {
            throw new InvalidOperationException($"Command '{commandName}' is not supported by the Z-Wave plugin.");
        }

        await DispatchSetValueAsync(envelope, cancellationToken);
    }

    public async Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (!TryParseSourceId(deviceSourceId, out var nodeId))
        {
            throw new ArgumentException($"deviceSourceId '{deviceSourceId}' is not a Z-Wave natural key", nameof(deviceSourceId));
        }

        if (!_deviceRegistry.TryGetValue(deviceSourceId, out var discovered))
        {
            throw new KeyNotFoundException(_deadNodes.ContainsKey(nodeId)
                ? $"Z-Wave node {nodeId} is dead: it has not answered since zwave-js started. The command was not sent."
                : $"Z-Wave node {nodeId} is not ready or has left the network: the adapter does not describe it. The command was not sent.");
        }

        var wirePayload = ZWaveCommandTranslator.Translate(command, discovered);

        _logger.LogDebug(
            "[ZWave:{InstanceId}] SendDeviceCommandAsync (typed): sourceId={SourceId}, deviceType={DeviceType}, payload={Payload}",
            _instanceId, deviceSourceId, command.DeviceType, JsonSerializer.Serialize(wirePayload, ZWavePluginJson.Default.IReadOnlyDictionaryStringObject));

        var envelopes = wirePayload
            .Select(entry => ZWaveCommandClassMapper.TryBuildCommand(_adapterInstanceId, nodeId, entry.Key, entry.Value)
                ?? throw new InvalidOperationException($"Command feature '{entry.Key}' is not supported by the Z-Wave plugin."))
            .ToList();

        foreach (var envelope in envelopes)
        {
            await DispatchSetValueAsync(envelope, cancellationToken);
        }
    }

    private async Task DispatchSetValueAsync(ZwaveCommandEnvelope envelope, CancellationToken cancellationToken)
    {
        if (_commandSender is null)
        {
            throw new InvalidOperationException(
                "The workloads.command facade is not available (permission not granted); the Z-Wave command " +
                "cannot be delivered to the sidecar.");
        }

        var command = new AdapterCommand(
            CommandKind: ZwaveCommandKinds.SetValue,
            CorrelationId: envelope.CorrelationId == Guid.Empty ? Guid.NewGuid() : envelope.CorrelationId,
            PayloadJson: JsonSerializer.Serialize(envelope, ZWavePluginJson.Default.ZwaveCommandEnvelope));

        var result = await _commandSender.SendAdapterCommandAndAwaitAsync(AdapterWorkloadId, command, AdapterReplyTimeout, cancellationToken);
        RecordSession(result.Outcome);

        if (result.Outcome == WorkloadCommandAwaitOutcome.Timeout || result.Response is { ErrorCode: ZwaveErrorCodes.CommandTimedOut })
        {
            throw new TimeoutException(result.Response is { } response ? DescribeRefusal(response) : DescribeAwaitOutcome(result.Outcome));
        }
        if (result.Outcome != WorkloadCommandAwaitOutcome.Completed || result.Response is null)
        {
            throw new InvalidOperationException(DescribeAwaitOutcome(result.Outcome));
        }
        if (!result.Response.Success)
        {
            throw new InvalidOperationException(DescribeRefusal(result.Response));
        }
    }

    public bool SupportsTypedCommands => true;

    public bool SupportsRedescribe => true;

    public async ValueTask<RedescribeResult> RedescribeDeviceAsync(
        string deviceSourceId, RedescribeOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expectedPrefix = $"{_adapterInstanceId}:";
        if (!deviceSourceId.StartsWith(expectedPrefix, StringComparison.Ordinal) ||
            !TryParseSourceId(deviceSourceId, out var nodeId))
        {
            return new RedescribeResult.Unreachable($"No known Z-Wave device matches '{deviceSourceId}'.");
        }

        if (_commandSender is null)
        {
            return !options.Interview && _knownNodes.TryGetValue(nodeId, out var cachedWithoutSender)
                ? DescribeCurrent(cachedWithoutSender, deviceSourceId)
                : options.Interview
                    ? new RedescribeResult.NotSupported("Z-Wave adapter is not ready.")
                    : new RedescribeResult.Unreachable($"No known Z-Wave device matches '{deviceSourceId}'.");
        }

        WorkloadSessionOwnership ownership;
        try
        {
            ownership = await _commandSender.GetSessionOwnershipAsync(AdapterWorkloadId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve Z-Wave adapter ownership for redescribe");
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }
        if (ownership == WorkloadSessionOwnership.Remote)
        {
            return new RedescribeResult.NotOwner();
        }
        if (!options.Interview)
        {
            if (!_knownNodes.TryGetValue(nodeId, out var current))
            {
                return new RedescribeResult.Unreachable($"No known Z-Wave device matches '{deviceSourceId}'.");
            }

            return DescribeCurrent(current, deviceSourceId);
        }

        if (ownership is WorkloadSessionOwnership.NoTarget or WorkloadSessionOwnership.NoSession)
        {
            return new RedescribeResult.NotSupported("Z-Wave adapter session is not ready.");
        }

        if (ownership != WorkloadSessionOwnership.Local)
        {
            return await InterviewAsync(deviceSourceId, nodeId, cancellationToken);
        }

        var pending = new PendingRedescribe();
        _pendingRedescribes[nodeId] = pending;
        RedescribeResult? outcome = null;
        try
        {
            outcome = await InterviewAsync(deviceSourceId, nodeId, cancellationToken);
            return outcome;
        }
        finally
        {
            if (SettleRedescribe(nodeId, pending, outcome is RedescribeResult.Described) is { } unannounced)
            {
                try
                {
                    await _hostServices.DeviceEvents.DeviceDiscoveredAsync(unannounced, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[ZWave:{InstanceId}] could not announce {SourceId} after its redescribe ended",
                        _instanceId, unannounced.SourceId);
                }
            }
        }
    }

    private async ValueTask<RedescribeResult> InterviewAsync(string deviceSourceId, int nodeId, CancellationToken cancellationToken)
    {
        var correlationId = Guid.NewGuid();
        var control = new ZwaveControlCommand(_adapterInstanceId, correlationId, "refresh_info", nodeId, null);
        var command = new AdapterCommand(ZwaveCommandKinds.Control, correlationId, JsonSerializer.Serialize(control, ZWavePluginJson.Default.ZwaveControlCommand));
        WorkloadCommandAwaitResult result;
        try
        {
            result = await _commandSender!.SendAdapterCommandAndAwaitAsync(
                AdapterWorkloadId, command, TimeSpan.FromSeconds(120), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Z-Wave redescribe request failed for {SourceId}", deviceSourceId);
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }

        if (result.Outcome != WorkloadCommandAwaitOutcome.Completed || result.Response is null)
        {
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }
        if (!result.Response.Success)
        {
            if (string.Equals(result.Response.ErrorCode, ZwaveErrorCodes.UnknownNode, StringComparison.Ordinal))
            {
                return new RedescribeResult.Unreachable($"No known Z-Wave device matches '{deviceSourceId}'.");
            }
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }

        ZwaveDiscoveryEnvelope? refreshed;
        try
        {
            refreshed = string.IsNullOrWhiteSpace(result.Response.PayloadJson)
                ? null
                : JsonSerializer.Deserialize(result.Response.PayloadJson, ZWavePluginJson.Default.ZwaveDiscoveryEnvelope);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Z-Wave redescribe returned malformed node data for {SourceId}", deviceSourceId);
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }
        if (refreshed is null || refreshed.NodeId != nodeId)
        {
            return new RedescribeResult.NotSupported("Z-Wave adapter is not ready.");
        }

        lock (_discoveryGate)
        {
            var newerFrame = _pendingRedescribes.TryGetValue(nodeId, out var pending) ? pending.Absorbed : null;
            return new RedescribeResult.Described([newerFrame ?? ApplyDiscovery(refreshed)], [], []);
        }
    }

    private TypedDiscoveredDevice? SettleRedescribe(int nodeId, PendingRedescribe pending, bool described)
    {
        lock (pending)
        {
            if (described && pending.Absorbed is null)
            {
                pending.AwaitingFrame = true;
                return null;
            }
            Retire(nodeId, pending);
            return described ? null : pending.Absorbed;
        }
    }

    private bool AbsorbedByRedescribe(int nodeId, TypedDiscoveredDevice typed)
    {
        ExpireSettledRedescribes(exceptNodeId: nodeId);
        if (!_pendingRedescribes.TryGetValue(nodeId, out var pending)) return false;
        lock (pending)
        {
            if (pending.Settled) return false;
            if (pending.AwaitingFrame)
            {
                Retire(nodeId, pending);
            }
            else
            {
                pending.Absorbed = typed;
            }
            return true;
        }
    }

    private void ExpireSettledRedescribes(int? exceptNodeId)
    {
        foreach (var (nodeId, pending) in _pendingRedescribes)
        {
            if (nodeId == exceptNodeId) continue;
            lock (pending)
            {
                if (pending.AwaitingFrame && !pending.Settled) Retire(nodeId, pending);
            }
        }
    }

    private void Retire(int nodeId, PendingRedescribe pending)
    {
        pending.Settled = true;
        _pendingRedescribes.TryRemove(new KeyValuePair<int, PendingRedescribe>(nodeId, pending));
    }

    private sealed class PendingRedescribe
    {
        public TypedDiscoveredDevice? Absorbed { get; set; }
        public bool AwaitingFrame { get; set; }
        public bool Settled { get; set; }
    }

    public PluginHealthReport GetHealth()
    {
        if (_commandSender is null)
        {
            return new PluginHealthReport(PluginHealthStatus.Degraded,
                "workloads.command facade not granted; cannot command the Z-Wave sidecar.", DateTimeOffset.UtcNow);
        }

        var (status, message) = (Session: _session, Controller: _controller) switch
        {
            { Session: WorkloadSessionOwnership.NoSession or WorkloadSessionOwnership.NoTarget } =>
                (PluginHealthStatus.Unknown, "The Z-Wave adapter is not connected to Reeve, so the state of its controller is not known."),
            { Session: WorkloadSessionOwnership.Remote } =>
                (PluginHealthStatus.Unknown, "Another backend replica holds the session of the Z-Wave adapter and reports its controller."),
            { Controller: null } => (PluginHealthStatus.Unknown, "Waiting for the Z-Wave adapter to report its controller."),
            { Controller: { Ready: false } controller } => (PluginHealthStatus.Unhealthy, $"The Z-Wave controller is not available. {controller.Error}"),
            _ => (PluginHealthStatus.Healthy, "The Z-Wave controller is connected."),
        };
        return new PluginHealthReport(status, message, DateTimeOffset.UtcNow);
    }

    private sealed record ControllerReport(bool Ready, string? Error);

    private async Task ProcessControllerReportAsync(ControllerReport report)
    {
        _controller = report;
        _session = WorkloadSessionOwnership.Local;
        if (report.Ready) return;

        foreach (var sourceId in _deviceRegistry.Keys)
        {
            await _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, online: false, CancellationToken.None);
        }
    }

    public Task<IReadOnlyDictionary<string, object?>> CollectAsync(CancellationToken ct)
    {
        IReadOnlyDictionary<string, object?> data = new Dictionary<string, object?>
        {
            ["adapterOnline"] = _session is WorkloadSessionOwnership.Local or WorkloadSessionOwnership.Remote,
            ["controllerReady"] = _controller?.Ready,
            ["adapterInstanceId"] = _adapterInstanceId,
            ["knownNodeCount"] = _deviceRegistry.Count,
            ["undescribedDeadNodeCount"] = _deadNodes.Keys.Count(nodeId => !_deviceRegistry.ContainsKey(BuildSourceId(nodeId))),
            ["commandFacadeGranted"] = _commandSender is not null
        };
        return Task.FromResult(data);
    }

    public async ValueTask DisposeAsync() => await StopWatchingSessionAsync();

    private async Task ProcessValueUpdateAsync(string payload)
    {
        var envelope = JsonSerializer.Deserialize(payload, ZWavePluginJson.Default.ZwaveValueUpdateEnvelope);
        if (envelope is null) return;
        if (ZWaveSecretCommandClasses.Ids.Contains(envelope.CommandClass)) return;

        var sourceId = BuildSourceId(envelope.NodeId);
        if (IsMultiEndpointSwitch(sourceId) && envelope.CommandClass == ZWaveCommandClassMapper.CommandClassIds.SwitchBinary
            && envelope.Endpoint is null or 0)
        {
            return;
        }

        if (envelope.CommandClass == ZWaveCommandClassMapper.CommandClassIds.CentralScene
            && string.Equals(envelope.Property, ZWaveCommandClassMapper.CentralSceneProperty, StringComparison.Ordinal)
            && _deviceRegistry.ContainsKey(sourceId))
        {
            await ProcessCentralSceneEventAsync(envelope, payload);
            return;
        }

        if (!ZWaveCommandClassMapper.CarriesState(envelope))
        {
            return;
        }

        _deviceRegistry.TryGetValue(sourceId, out var registered);
        var mapped = ZWaveCommandClassMapper.TryMap(envelope, registered);
        if (mapped is null)
        {
            if (registered is not (null or DiscoveredUnknownDevice)) return;

            _logger.Log(
                _unmappedCommandClassesWarned.TryAdd((envelope.NodeId, envelope.CommandClass), 0) ? LogLevel.Warning : LogLevel.Debug,
                "[ZWave:{InstanceId}] unmapped command class {CC} ({CCName}) for node {NodeId}, surfacing as RawValueChange",
                _instanceId, envelope.CommandClass, envelope.CommandClassName, envelope.NodeId);

            var rawJson = JsonSerializer.Serialize(
                new ZwaveRawValueChange(envelope.CommandClassName, envelope.Property, envelope.PropertyKey, envelope.Value),
                ZWavePluginJson.Default.ZwaveRawValueChange);
            await _hostServices.DeviceEvents.DeviceStateChangedAsync(BuildSourceId(envelope.NodeId), rawJson, CancellationToken.None);
            return;
        }

        var mergedState = _reportedState.GetOrAdd(sourceId, static _ => new ConcurrentDictionary<string, object?>(StringComparer.Ordinal));
        mergedState[mapped.FeatureKey] = mapped.Value;
        if (mapped.FeatureKey == ZWaveCommandClassMapper.BatteryLevelKey) mergedState[ZWaveCommandClassMapper.BatteryLowKey] = false;
        var stateJson = JsonSerializer.Serialize(mergedState, ZWavePluginJson.Default.IDictionaryStringObject);

        if (_deviceRegistry.TryGetValue(sourceId, out var discovered))
        {
            var canonical = ZWaveStateParser.Parse(
                discovered, id: Guid.Empty, sourceId: sourceId,
                friendlyName: discovered.FriendlyName, rawPayload: stateJson, online: true, lastUpdateUtc: null);

            if (canonical is not null)
            {
                await _hostServices.DeviceEvents.DeviceStateChangedAsync(sourceId, canonical, stateJson, CancellationToken.None);
                return;
            }
        }

        await _hostServices.DeviceEvents.DeviceStateChangedAsync(sourceId, stateJson, CancellationToken.None);
    }

    private async Task ProcessCentralSceneEventAsync(ZwaveValueUpdateEnvelope envelope, string rawPayload)
    {
        var (eventType, payload) = ZWaveCommandClassMapper.MapZWaveCentralSceneToEvent(envelope.PropertyKey, envelope.Value);

        DateTimeOffset? observedAt = envelope.Timestamp == default ? null : envelope.Timestamp;

        var @event = new Reeve.Contracts.DeviceEventOccurredEvent(
            DeviceId: Guid.Empty,
            EventType: eventType,
            Payload: payload,
            OccurredAtUtc: envelope.Timestamp == default ? DateTimeOffset.UtcNow : envelope.Timestamp);

        await _hostServices.DeviceEvents.DeviceEventOccurredAsync(BuildSourceId(envelope.NodeId), @event, rawPayload: rawPayload, observedAtUtc: observedAt, cancellationToken: CancellationToken.None);
    }

    private async Task ProcessDiscoveryAsync(ZwaveDiscoveryEnvelope envelope)
    {
        TypedDiscoveredDevice typed;
        lock (_discoveryGate)
        {
            typed = ApplyDiscovery(envelope);
            if (AbsorbedByRedescribe(envelope.NodeId, typed)) return;
        }

        await _hostServices.DeviceEvents.DeviceDiscoveredAsync(typed, CancellationToken.None);
    }

    private Task ProcessReachabilityAsync(int nodeId, bool reachable)
    {
        if (reachable) _deadNodes.TryRemove(nodeId, out _);
        else _deadNodes[nodeId] = 0;
        return _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(BuildSourceId(nodeId), reachable, CancellationToken.None);
    }

    private async Task ProcessNodeRemovedAsync(int nodeId)
    {
        _knownNodes.TryRemove(nodeId, out _);
        _deadNodes.TryRemove(nodeId, out _);
        var sourceId = BuildSourceId(nodeId);
        _deviceRegistry.TryRemove(sourceId, out _);
        _reportedState.TryRemove(sourceId, out _);
        await _hostServices.DeviceEvents.DeviceAvailabilityChangedAsync(sourceId, online: false, CancellationToken.None);
    }

    private TypedDiscoveredDevice ApplyDiscovery(ZwaveDiscoveryEnvelope envelope)
    {
        _knownNodes[envelope.NodeId] = envelope;
        var sourceId = BuildSourceId(envelope.NodeId);
        var typed = ClassifyNodeSnapshot(envelope);
        PruneReportedState(sourceId, typed);
        SeedReportedState(sourceId, envelope, typed);
        _deviceRegistry[sourceId] = typed;
        return typed;
    }

    private string BuildSourceId(int nodeId) => $"{_adapterInstanceId}:{nodeId}";

    private TypedDiscoveredDevice ClassifyNodeSnapshot(ZwaveDiscoveryEnvelope envelope)
    {
        var sourceId = BuildSourceId(envelope.NodeId);
        return ZWaveCommandClassMapper.ClassifyDiscoveredDevice(
            sourceId, BuildFriendlyName(envelope), envelope.Values ?? Array.Empty<ZwaveNodeValueDescriptor>());
    }

    private RedescribeResult DescribeCurrent(ZwaveDiscoveryEnvelope envelope, string sourceId)
    {
        var typed = ClassifyNodeSnapshot(envelope);
        PruneReportedState(sourceId, typed);
        SeedReportedState(sourceId, envelope, typed);
        _deviceRegistry[sourceId] = typed;
        return new RedescribeResult.Described([typed], [], []);
    }

    private void SeedReportedState(string sourceId, ZwaveDiscoveryEnvelope snapshot, TypedDiscoveredDevice typed)
    {
        if (typed is not DiscoveredSwitchDevice) return;
        var state = _reportedState.GetOrAdd(sourceId, static _ => new ConcurrentDictionary<string, object?>(StringComparer.Ordinal));
        foreach (var value in snapshot.Values ?? Array.Empty<ZwaveNodeValueDescriptor>())
        {
            if (IsMultiEndpointSwitch(typed) && value.CommandClass == ZWaveCommandClassMapper.CommandClassIds.SwitchBinary
                && value.Endpoint is null or 0)
            {
                continue;
            }

            var update = new ZwaveValueUpdateEnvelope(snapshot.AdapterInstanceId, snapshot.NodeId,
                value.CommandClassName, value.CommandClass, value.Endpoint, value.Property, value.PropertyKey,
                value.CurrentValue, value.Unit, snapshot.Timestamp, 0, value.PropertyKeyName);
            var mapped = ZWaveCommandClassMapper.TryMap(update, typed);
            if (mapped is not null) state.TryAdd(mapped.FeatureKey, mapped.Value);
        }
    }

    private bool IsMultiEndpointSwitch(string sourceId) =>
        _deviceRegistry.TryGetValue(sourceId, out var typed) && IsMultiEndpointSwitch(typed);

    private static bool IsMultiEndpointSwitch(TypedDiscoveredDevice typed) =>
        typed is DiscoveredSwitchDevice switches && switches.Channels.Any(channel => channel.SourceId is not null);

    private void PruneReportedState(string sourceId, TypedDiscoveredDevice current)
    {
        if (!_reportedState.TryGetValue(sourceId, out var state)) return;
        if (_deviceRegistry.TryGetValue(sourceId, out var previous) && previous.GetType() != current.GetType())
        {
            _reportedState.TryRemove(sourceId, out _);
            return;
        }

        if (current is not DiscoveredSwitchDevice switches) return;
        var keys = switches.Channels.Select(channel => channel.StateKey).ToHashSet(StringComparer.Ordinal);
        foreach (var key in state.Keys.Where(key => key.StartsWith("state_ep", StringComparison.Ordinal) || key == "state")
                     .Where(key => !keys.Contains(key)))
        {
            state.TryRemove(key, out _);
        }
    }

    private static string BuildFriendlyName(ZwaveDiscoveryEnvelope env)
    {
        if (!string.IsNullOrWhiteSpace(env.Label)) return env.Label!;
        if (!string.IsNullOrWhiteSpace(env.Manufacturer)) return $"{env.Manufacturer} Node {env.NodeId}";
        return $"Z-Wave Node {env.NodeId}";
    }

    private bool TryParseSourceId(string sourceId, out int nodeId)
    {
        nodeId = 0;
        if (string.IsNullOrEmpty(sourceId)) return false;
        var idx = sourceId.IndexOf(':');
        if (idx < 0) return int.TryParse(sourceId, NumberStyles.Integer, CultureInfo.InvariantCulture, out nodeId);
        var sub = sourceId[(idx + 1)..];
        return int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out nodeId);
    }

    private static object? UnboxJson(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => el.TryGetInt64(out var l) ? l : el.GetDouble(),
        JsonValueKind.String => el.GetString(),
        JsonValueKind.Null => null,
        _ => el.ToString()
    };
}
