using System.Globalization;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave.Contracts;

namespace Reeve.Adapters.ZWave;

public sealed class SessionBridge : BackgroundService, IWorkloadSessionOwner
{
    public const string SetValueCommandKind = ZwaveCommandKinds.SetValue;

    public const string ControlCommandKind = ZwaveCommandKinds.Control;

    private readonly ILogger<SessionBridge> _logger;
    private readonly ZWaveAdapterOptions _options;
    private readonly IZwaveJsWebSocketClient _wsClient;
    private readonly ZwaveJsServerSupervisor _supervisor;
    private readonly IZwaveJsHealthSource _health;
    private readonly ZWaveMetrics _metrics;
    private readonly IWorkloadClientTransportFactory? _transportFactory;
    private readonly TimeProvider _time;

    private readonly ConcurrentDictionary<int, NodeInfo> _knownNodes = new();
    private readonly ConcurrentDictionary<int, PendingNodeRefresh> _pendingNodeRefreshes = new();
    private readonly ConcurrentDictionary<int, long> _nodeGenerations = new();
    private readonly ConcurrentDictionary<int, object> _nodeLocks = new();
    internal TimeSpan RefreshInterviewTimeout { get; set; } = TimeSpan.FromSeconds(120);
    private long _connectionGeneration;
    private volatile bool _discoveryReady;
    private readonly ConcurrentDictionary<string, DeviceStateMessage> _latestState = new();
    private long _valueSequence;
    private long _reseedFloor;

    private WorkloadSessionClient? _client;
    private readonly object _inclusionLock = new();
    private ZwaveInclusionStatus _inclusion = InclusionPhase(ZwaveInclusionPhases.Idle);
    private string? _inclusionOwner;
    private DateTimeOffset _inclusionOwnerSeenAt;
    private long _inclusionGeneration;
    private readonly SemaphoreSlim _inclusionCommand = new(1, 1);
    private static readonly TimeSpan InclusionLease = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _loopWake = new(0, 1);

    private readonly object _healthLock = new();
    private AdapterHealthMessage? _lastPublishedHealth;

    public SessionBridge(
        ILogger<SessionBridge> logger,
        IOptions<ZWaveAdapterOptions> options,
        IZwaveJsWebSocketClient wsClient,
        ZwaveJsServerSupervisor supervisor,
        ZWaveMetrics metrics,
        IWorkloadClientTransportFactory? transportFactory = null,
        IZwaveJsHealthSource? healthSource = null,
        TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _options = options.Value;
        _wsClient = wsClient;
        _supervisor = supervisor;
        _health = healthSource ?? supervisor;
        _metrics = metrics;
        _transportFactory = transportFactory;
        _time = timeProvider ?? TimeProvider.System;

        _wsClient.NodeValueUpdated += OnNodeValueUpdatedAsync;
        _wsClient.NodeAdded += OnNodeAddedAsync;
        _wsClient.NodeRemoved += OnNodeRemovedAsync;
        _wsClient.NodeInterviewCompleted += OnNodeInterviewCompletedAsync;
        _wsClient.NodeInterviewFailed += OnNodeInterviewFailedAsync;
        _wsClient.Disconnected += OnWebSocketDisconnectedAsync;
        _wsClient.InclusionProgress += OnInclusionProgressAsync;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _supervisor.StartAsync(stoppingToken);

        var sessionOptions = BuildSessionOptions();
        var transportFactory = _transportFactory
            ?? new ClientWebSocketTransportFactory(sessionOptions.GatewayUrl, ReadWorkloadToken);
        await using var client = new WorkloadSessionClient(sessionOptions, transportFactory, this);
        _client = client;

        var session = client.RunAsync(stoppingToken);
        var pump = RunAdapterLoopAsync(stoppingToken);
        await Task.WhenAll(session, pump);
    }

    private static readonly TimeSpan InitialConnectBackoff = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan MaxConnectBackoff = TimeSpan.FromSeconds(2);

    internal async Task RunAdapterLoopAsync(CancellationToken stoppingToken)
    {
        var connectBackoff = InitialConnectBackoff;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_health.IsHealthy && !_wsClient.IsConnected)
                {
                    var endpoint = new Uri($"ws://127.0.0.1:{_options.ZwaveJsServerPort}");
                    try
                    {
                        _discoveryReady = false;
                        MarkReseedFloor();
                        await _wsClient.ConnectAsync(endpoint, stoppingToken);
                        await _wsClient.SetApiSchemaAsync(stoppingToken);
                        await _wsClient.StartListeningAsync(stoppingToken);
                        _discoveryReady = true;
                        _logger.LogInformation("WebSocket connected to zwave-js-server on port {Port}", _options.ZwaveJsServerPort);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Failed to connect WebSocket to zwave-js-server");
                        await _wsClient.DisconnectAsync(CancellationToken.None);
                        _loopWake.Wait(0);
                    }
                }

                PublishHealthIfChanged();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in SessionBridge adapter loop");
            }

            TimeSpan delay;
            if (_wsClient.IsConnected)
            {
                connectBackoff = InitialConnectBackoff;
                delay = _options.StatePublishInterval;
            }
            else
            {
                delay = connectBackoff;
                connectBackoff = TimeSpan.FromTicks(Math.Min(MaxConnectBackoff.Ticks, connectBackoff.Ticks * 2));
            }

            try { await _loopWake.WaitAsync(delay, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void AttachClientForTest(WorkloadSessionClient client) => _client = client;
    internal void SetDiscoveryReadyForTest() => _discoveryReady = true;

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var devices = _knownNodes.Values
            .Select(BuildDiscoveredMessage)
            .ToList();
        var states = _latestState.Values.Where(IsForwarded).ToList();
        return ValueTask.FromResult(new SnapshotPayload(devices, states));
    }

    public async ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return command.CommandKind switch
            {
                SetValueCommandKind => await HandleSetValueAsync(command),
                ControlCommandKind => await HandleControlAsync(command, cancellationToken),
                _ => Fail(command.CorrelationId, "unknown_command", $"Command kind '{command.CommandKind}' not supported"),
            };
        }
        catch (ZwaveJsProtocolException ex)
        {
            return Fail(command.CorrelationId, ex.ErrorCode ?? ZwaveErrorCodes.ProtocolError, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling command {Kind} (correlation {CorrelationId})", command.CommandKind, command.CorrelationId);
            return Fail(command.CorrelationId, "handler_error", ex.Message);
        }
    }

    private async Task<AdapterCommandResponse> HandleSetValueAsync(AdapterCommand command)
    {
        var cmd = Deserialize(command.PayloadJson, ZWaveAdapterJson.Default.ZwaveCommandEnvelope);
        if (cmd is null)
        {
            return Fail(command.CorrelationId, "invalid_payload", "set_value command payload was empty or malformed");
        }

        if (!_wsClient.IsConnected)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                $"Received set_value for node {cmd.NodeId} but the zwave-js WebSocket is not connected");
        }

        var args = new NodeSetValueArgs(
            NodeId: cmd.NodeId,
            ValueId: new NodeValueId(cmd.CommandClass, cmd.Property, cmd.Endpoint, cmd.PropertyKey),
            Value: cmd.Value);

        var result = await _wsClient.NodeSetValueAsync(args, CancellationToken.None);
        if (result.Success && ZwaveJsSetValueStatus.RefusalOf(result) is { } refusal)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.SetValueFailed,
                $"Node {cmd.NodeId} did not take {cmd.CommandClassName} {cmd.Property}: {refusal}");
        }
        return new AdapterCommandResponse(command.CorrelationId, result.Success, result.ErrorCode, result.Message);
    }

    private async Task<AdapterCommandResponse> HandleControlAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        var cmd = Deserialize(command.PayloadJson, ZWaveAdapterJson.Default.ZwaveControlCommand);
        if (cmd is null)
        {
            return Fail(command.CorrelationId, "invalid_payload", "control command payload was empty or malformed");
        }

        if (string.Equals(cmd.Action, "refresh_info", StringComparison.OrdinalIgnoreCase) && cmd.NodeId.HasValue)
        {
            return await RefreshNodeInfoAsync(command.CorrelationId, cmd.NodeId.Value, cancellationToken);
        }

        if (string.Equals(cmd.Action, "inclusion_status", StringComparison.OrdinalIgnoreCase))
        {
            ZwaveInclusionStatus status;
            lock (_inclusionLock)
            {
                if (IsForeignFlow(cmd.FlowId))
                {
                    return Fail(command.CorrelationId, ZwaveErrorCodes.InclusionPhaseMismatch, ForeignFlowMessage);
                }
                if (cmd.FlowId is not null && cmd.FlowId == _inclusionOwner) _inclusionOwnerSeenAt = _time.GetUtcNow();
                status = _inclusion;
            }
            return new AdapterCommandResponse(command.CorrelationId, true, null, null,
                JsonSerializer.Serialize(status, ZWaveAdapterJson.Default.ZwaveInclusionStatus));
        }

        var result = cmd.Action.ToLowerInvariant() switch
        {
            "begin_inclusion" => await BeginInclusionAsync(cmd),
            "stop_inclusion" => await StopInclusionAsync(cmd),
            "grant_security_classes" => await GrantSecurityClassesAsync(cmd),
            "validate_dsk_and_enter_pin" => await ValidateDskAndEnterPinAsync(cmd),
            _ => new ZwaveJsResultEnvelope(string.Empty, false, null, "unknown_action", $"Action '{cmd.Action}' not supported"),
        };

        return new AdapterCommandResponse(command.CorrelationId, result.Success, result.ErrorCode, result.Message);
    }

    private async Task<AdapterCommandResponse> RefreshNodeInfoAsync(Guid correlationId, int nodeId, CancellationToken cancellationToken)
    {
        if (!_wsClient.IsConnected)
        {
            return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                "The Z-Wave controller session is not ready to refresh node information.");
        }

        if (!_discoveryReady)
        {
            return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                "The Z-Wave node inventory is not ready to refresh.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(RefreshInterviewTimeout);
        var pending = new PendingNodeRefresh();
        pending.SetCancellationSource(timeout);
        var nodeLock = GetNodeLock(nodeId);
        long nodeGeneration;
        var connectionGeneration = Volatile.Read(ref _connectionGeneration);
        lock (nodeLock)
        {
            if (!_knownNodes.ContainsKey(nodeId))
            {
                return Fail(correlationId, ZwaveErrorCodes.UnknownNode, $"Z-Wave node {nodeId} is unknown.");
            }
            if (!_pendingNodeRefreshes.TryAdd(nodeId, pending))
            {
                return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                    $"A refresh for Z-Wave node {nodeId} is already in progress.");
            }
            nodeGeneration = _nodeGenerations.GetValueOrDefault(nodeId);
        }

        var committed = false;
        try
        {
            var refreshTask = _wsClient.RefreshInfoAsync(nodeId, timeout.Token);
            var firstCompletion = await Task.WhenAny(refreshTask, pending.Completion.Task);
            if (firstCompletion == pending.Completion.Task)
            {
                var terminal = await pending.Completion.Task;
                if (!terminal.Completed)
                {
                    timeout.Cancel();
                    try { await refreshTask; } catch (OperationCanceledException) { }
                    return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                        $"The interview for Z-Wave node {nodeId} was interrupted.");
                }
            }

            var result = await refreshTask;
            if (!result.Success)
            {
                var code = IsUnknownNodeError(result.ErrorCode)
                    ? ZwaveErrorCodes.UnknownNode
                    : ZwaveErrorCodes.ZwaveJsServerNotReady;
                return Fail(correlationId, code, result.Message ?? "The Z-Wave controller could not refresh node information.");
            }

            var outcome = await pending.Completion.Task.WaitAsync(timeout.Token);
            if (!outcome.Completed)
            {
                return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                    $"The interview for Z-Wave node {nodeId} failed.");
            }

            var refreshedNode = await _wsClient.GetCurrentNodeInfoAsync(nodeId, timeout.Token);
            if (refreshedNode is null)
            {
                return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                    $"Current node information for Z-Wave node {nodeId} is unavailable after interview.");
            }

            lock (nodeLock)
            {
                if (_nodeGenerations.GetValueOrDefault(nodeId) != nodeGeneration ||
                    Volatile.Read(ref _connectionGeneration) != connectionGeneration ||
                    !_knownNodes.ContainsKey(nodeId))
                {
                    return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                        $"Z-Wave node {nodeId} changed ownership or was removed during refresh.");
                }
                _knownNodes[nodeId] = refreshedNode;
                committed = true;
                _client?.PublishAsync(BuildDiscoveredMessage(refreshedNode));
            }
            return new AdapterCommandResponse(correlationId, true, null, null,
                JsonSerializer.Serialize(BuildDiscoveryEnvelope(refreshedNode), ZWaveAdapterJson.Default.ZwaveDiscoveryEnvelope));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ZwaveJsProtocolException ex)
        {
            var code = IsUnknownNodeError(ex.ErrorCode)
                ? ZwaveErrorCodes.UnknownNode
                : ZwaveErrorCodes.ZwaveJsServerNotReady;
            return Fail(correlationId, code, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refresh Z-Wave node {NodeId}", nodeId);
            return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady, ex.Message);
        }
        finally
        {
            NodeInfo? deferred = null;
            List<DeviceStateMessage> reseeded = [];
            lock (nodeLock)
            {
                _pendingNodeRefreshes.TryRemove(new KeyValuePair<int, PendingNodeRefresh>(nodeId, pending));
                if (!committed && pending.DeferredNode is { } node &&
                    pending.Completion.Task is { IsCompletedSuccessfully: true, Result.Completed: true } &&
                    Volatile.Read(ref _connectionGeneration) == connectionGeneration)
                {
                    deferred = node;
                    reseeded = ApplyNodeLocked(node);
                }
            }
            if (deferred is not null)
            {
                PublishNode(deferred, reseeded);
            }
        }
    }

    private static bool IsUnknownNodeError(string? errorCode) =>
        string.Equals(errorCode, ZwaveErrorCodes.UnknownNode, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(errorCode, "node_not_found", StringComparison.OrdinalIgnoreCase);

    private ZwaveDiscoveryEnvelope BuildDiscoveryEnvelope(NodeInfo node) => new(
        AdapterInstanceId: _options.EffectiveInstanceId,
        NodeId: node.NodeId,
        EventKind: "node-added",
        Manufacturer: node.Manufacturer,
        Label: node.Label,
        ProductId: node.ProductId,
        ProductType: node.ProductType,
        DeviceClass: node.DeviceClass,
        Values: BuildValueDescriptors(node),
        Timestamp: DateTimeOffset.UtcNow);

    private List<ZwaveNodeValueDescriptor>? BuildValueDescriptors(NodeInfo node)
    {
        var sourceId = BuildSourceId(node.NodeId);
        return node.Values?
            .Where(v => ZWaveForwardedCommandClasses.Ids.Contains(v.CommandClass))
            .Select(v =>
            {
                var current = _latestState.TryGetValue($"{sourceId}#{BuildValueId(v.CommandClass, v.Property, v.PropertyKey, v.Endpoint)}", out var latest)
                    ? (latest.Telemetry.TryGetValue("value", out var reported) ? reported : null)
                    : v.Value;
                return new ZwaveNodeValueDescriptor(
                    v.CommandClassName, v.CommandClass, v.Endpoint, v.Property, v.PropertyKey, v.Label, v.Unit, v.Writeable, current,
                    v.PropertyKeyName, v.EndpointLabel);
            })
            .ToList();
    }

    private async Task<ZwaveJsResultEnvelope> BeginInclusionAsync(ZwaveControlCommand cmd)
    {
        if (!TryMapInclusionStrategy(cmd.Strategy, out var strategy))
        {
            return Refusal(ZwaveErrorCodes.InvalidStrategy, $"Inclusion strategy '{cmd.Strategy}' is not supported.");
        }
        if (strategy != ZwaveJsInclusionStrategies.Insecure && !_options.NetworkKeysConfigured)
        {
            _metrics.NetworkKeyAccessRejections.Add(1);
            _logger.LogWarning("Refused begin_inclusion strategy={Strategy} because network_keys_configured=false", cmd.Strategy);
            return Refusal(ZwaveErrorCodes.S2InclusionDisabled,
                "Secure inclusion requires all four network keys to be configured");
        }

        var claim = TryClaimInclusion(cmd.FlowId, out var generation);
        if (claim == InclusionClaim.Abandoned)
        {
            return await TakeOverInclusionAsync(cmd.FlowId, strategy, generation);
        }
        if (claim == InclusionClaim.Refused)
        {
            return InclusionAlreadyRunning();
        }

        ZwaveJsResultEnvelope result;
        try
        {
            result = await SendInclusionCommandAsync(() => _wsClient.BeginInclusionAsync(new BeginInclusionArgs(new InclusionOptions(strategy)), CancellationToken.None));
        }
        catch
        {
            EndInclusion(InclusionPhase(ZwaveInclusionPhases.Idle));
            throw;
        }
        var controllerRefused = ControllerDeclined(result);
        if (result.Success && !controllerRefused) return result;

        EndInclusion(InclusionPhase(ZwaveInclusionPhases.Idle));
        return controllerRefused
            ? Refusal(ZwaveErrorCodes.ZwaveJsServerNotReady,
                "The controller did not start inclusion; it may be busy with another network operation.")
            : result;
    }

    private async Task<ZwaveJsResultEnvelope> SendInclusionCommandAsync(Func<Task<ZwaveJsResultEnvelope>> send)
    {
        await _inclusionCommand.WaitAsync();
        try
        {
            return await send();
        }
        finally
        {
            _inclusionCommand.Release();
        }
    }

    internal static bool TryMapInclusionStrategy(string? strategy, out int zwaveJsStrategy)
    {
        zwaveJsStrategy = ZwaveJsInclusionStrategies.Insecure;
        if (strategy is null) return true;
        if (!Enum.TryParse<ZwaveInclusionStrategy>(strategy, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            return false;
        }

        zwaveJsStrategy = parsed switch
        {
            ZwaveInclusionStrategy.Default => ZwaveJsInclusionStrategies.Default,
            ZwaveInclusionStrategy.SecurityS0 => ZwaveJsInclusionStrategies.SecurityS0,
            ZwaveInclusionStrategy.SecurityS2 => ZwaveJsInclusionStrategies.SecurityS2,
            _ => ZwaveJsInclusionStrategies.Insecure,
        };
        return true;
    }

    private async Task<ZwaveJsResultEnvelope> StopInclusionAsync(ZwaveControlCommand cmd)
    {
        string interruptedPhase;
        lock (_inclusionLock)
        {
            if (IsForeignFlow(cmd.FlowId))
            {
                return Refusal(ZwaveErrorCodes.InclusionPhaseMismatch, ForeignFlowMessage);
            }
            interruptedPhase = _inclusion.Phase;
            _inclusion = InclusionPhase(ZwaveInclusionPhases.Idle);
            _inclusionOwner = null;
            _inclusionGeneration++;
        }

        try
        {
            if (interruptedPhase == ZwaveInclusionPhases.GrantSecurityClasses)
            {
                await _wsClient.SendCommandAsync("controller.grant_security_classes",
                    new GrantSecurityClassesArgs(new InclusionGrant([], false)), CancellationToken.None);
            }
            else if (interruptedPhase == ZwaveInclusionPhases.ValidateDsk)
            {
                await _wsClient.SendCommandAsync("controller.validate_dsk_and_enter_pin",
                    new ValidateDskAndEnterPinArgs(string.Empty), CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refuse the pending {Phase} request before stopping inclusion", interruptedPhase);
        }
        return await SendInclusionCommandAsync(() => _wsClient.StopInclusionAsync(CancellationToken.None));
    }

    private enum InclusionClaim
    {
        Claimed,
        Abandoned,
        Refused,
    }

    private const string ForeignFlowMessage = "Inclusion on the controller belongs to another flow.";

    private InclusionClaim TryClaimInclusion(string? flowId, out long generation)
    {
        lock (_inclusionLock)
        {
            var now = _time.GetUtcNow();
            var phase = _inclusion.Phase;
            generation = _inclusionGeneration;
            if (phase == ZwaveInclusionPhases.WaitingForDevice && now - _inclusionOwnerSeenAt >= InclusionLease)
            {
                return InclusionClaim.Abandoned;
            }
            if (IsInclusionOpen(phase))
            {
                return InclusionClaim.Refused;
            }
            ClaimInclusionLocked(flowId, now);
            return InclusionClaim.Claimed;
        }
    }

    private void ClaimInclusionLocked(string? flowId, DateTimeOffset now)
    {
        _inclusion = InclusionPhase(ZwaveInclusionPhases.WaitingForDevice);
        _inclusionOwner = flowId;
        _inclusionOwnerSeenAt = now;
        _inclusionGeneration++;
    }

    private async Task<ZwaveJsResultEnvelope> TakeOverInclusionAsync(string? flowId, int strategy, long abandonedGeneration)
    {
        _logger.LogWarning("Taking over an inclusion whose flow has not polled for {LeaseSeconds}s", InclusionLease.TotalSeconds);
        try
        {
            var stopped = await SendInclusionCommandAsync(() => _wsClient.StopInclusionAsync(CancellationToken.None));
            if (!stopped.Success)
            {
                _logger.LogWarning("Could not stop the abandoned inclusion: {Error}", stopped.Message ?? stopped.ErrorCode);
                return InclusionAlreadyRunning();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not stop the abandoned inclusion");
            return InclusionAlreadyRunning();
        }

        ZwaveInclusionStatus previous;
        string? previousOwner;
        DateTimeOffset previousSeenAt;
        ZwaveInclusionStatus claimed;
        long claimedGeneration;
        lock (_inclusionLock)
        {
            if (IsInclusionOpen(_inclusion.Phase)
                && (_inclusion.Phase != ZwaveInclusionPhases.WaitingForDevice || _inclusionGeneration != abandonedGeneration))
            {
                return InclusionAlreadyRunning();
            }
            previous = _inclusion;
            previousOwner = _inclusionOwner;
            previousSeenAt = _inclusionOwnerSeenAt;
            ClaimInclusionLocked(flowId, _time.GetUtcNow());
            claimed = _inclusion;
            claimedGeneration = _inclusionGeneration;
        }

        var connectionGeneration = Volatile.Read(ref _connectionGeneration);
        ZwaveJsResultEnvelope result;
        try
        {
            result = await SendInclusionCommandAsync(() => _wsClient.BeginInclusionAsync(new BeginInclusionArgs(new InclusionOptions(strategy)), CancellationToken.None));
        }
        catch
        {
            RestoreInclusion(previous, previousOwner, previousSeenAt, claimed, claimedGeneration);
            throw;
        }
        if (result.Success && !ControllerDeclined(result))
        {
            lock (_inclusionLock)
            {
                var oldBootstrapEnded = _inclusion.Phase is ZwaveInclusionPhases.Included or ZwaveInclusionPhases.Failed
                    && Volatile.Read(ref _connectionGeneration) == connectionGeneration;
                if (_inclusionGeneration != claimedGeneration && oldBootstrapEnded) ClaimInclusionLocked(flowId, _time.GetUtcNow());
            }
            return result;
        }

        RestoreInclusion(previous, previousOwner, previousSeenAt, claimed, claimedGeneration);
        return result.Success ? InclusionAlreadyRunning() : result;
    }

    private void RestoreInclusion(
        ZwaveInclusionStatus previous, string? previousOwner, DateTimeOffset previousSeenAt,
        ZwaveInclusionStatus claimed, long claimedGeneration)
    {
        lock (_inclusionLock)
        {
            if (_inclusionGeneration != claimedGeneration) return;
            if (ReferenceEquals(_inclusion, claimed)) _inclusion = previous;
            _inclusionOwner = previousOwner;
            _inclusionOwnerSeenAt = previousSeenAt;
            _inclusionGeneration++;
        }
    }

    private static ZwaveJsResultEnvelope InclusionAlreadyRunning() =>
        Refusal(ZwaveErrorCodes.InclusionAlreadyRunning, "Inclusion is already running on the controller. Finish or cancel it first.");

    private static bool ControllerDeclined(ZwaveJsResultEnvelope result) =>
        (result.Result as JsonObject)?["success"] is JsonValue value && value.TryGetValue<bool>(out var succeeded) && !succeeded;

    private bool IsForeignFlow(string? flowId) =>
        IsInclusionOpen(_inclusion.Phase) && flowId is not null && _inclusionOwner is not null && flowId != _inclusionOwner;

    private static bool IsInclusionOpen(string phase) =>
        phase is ZwaveInclusionPhases.WaitingForDevice or ZwaveInclusionPhases.GrantSecurityClasses or ZwaveInclusionPhases.ValidateDsk;

    private async Task<ZwaveJsResultEnvelope> GrantSecurityClassesAsync(ZwaveControlCommand cmd)
    {
        if (TryAdvanceInclusion(ZwaveInclusionPhases.GrantSecurityClasses, cmd.FlowId,
                "The controller is not waiting for a security class grant.") is { } refusal)
        {
            return refusal;
        }

        return await _wsClient.SendCommandAsync("controller.grant_security_classes",
            new GrantSecurityClassesArgs(new InclusionGrant(cmd.SecurityClasses ?? [], cmd.ClientSideAuth ?? false)),
            CancellationToken.None);
    }

    private async Task<ZwaveJsResultEnvelope> ValidateDskAndEnterPinAsync(ZwaveControlCommand cmd)
    {
        if (cmd.Pin is null)
        {
            return Refusal(ZwaveErrorCodes.ProtocolError, "A PIN is required to validate the device key.");
        }
        if (TryAdvanceInclusion(ZwaveInclusionPhases.ValidateDsk, cmd.FlowId,
                "The controller is not waiting for the device PIN.") is { } refusal)
        {
            return refusal;
        }

        return await _wsClient.SendCommandAsync("controller.validate_dsk_and_enter_pin",
            new ValidateDskAndEnterPinArgs(cmd.Pin), CancellationToken.None);
    }

    private ZwaveJsResultEnvelope? TryAdvanceInclusion(string expectedPhase, string? flowId, string wrongPhaseMessage)
    {
        lock (_inclusionLock)
        {
            if (IsForeignFlow(flowId)) return Refusal(ZwaveErrorCodes.InclusionPhaseMismatch, ForeignFlowMessage);
            if (_inclusion.Phase != expectedPhase) return Refusal(ZwaveErrorCodes.InclusionPhaseMismatch, wrongPhaseMessage);
            _inclusion = InclusionPhase(ZwaveInclusionPhases.WaitingForDevice);
            _inclusionOwnerSeenAt = _time.GetUtcNow();
            return null;
        }
    }

    private Task OnInclusionProgressAsync(ZwaveJsInclusionEvent evt)
    {
        lock (_inclusionLock)
        {
            if (_inclusion.Phase == ZwaveInclusionPhases.Idle) return Task.CompletedTask;

            var previousPhase = _inclusion.Phase;
            _inclusion = evt.Name switch
            {
                "grant security classes" => InclusionPhase(ZwaveInclusionPhases.GrantSecurityClasses) with
                {
                    RequestedSecurityClasses = evt.RequestedSecurityClasses ?? [],
                    ClientSideAuth = evt.ClientSideAuth,
                },
                "validate dsk and enter pin" => InclusionPhase(ZwaveInclusionPhases.ValidateDsk) with { Dsk = evt.Dsk },
                "inclusion aborted" => InclusionPhase(ZwaveInclusionPhases.WaitingForDevice) with
                {
                    Message = "Secure bootstrapping was aborted.",
                },
                "inclusion failed" => InclusionPhase(ZwaveInclusionPhases.Failed) with
                {
                    Message = "The controller could not include the device.",
                },
                "node added" => InclusionPhase(ZwaveInclusionPhases.Included) with
                {
                    NodeId = evt.NodeId,
                    LowSecurity = evt.LowSecurity,
                    Message = _inclusion.Message,
                },
                _ => _inclusion,
            };
            if (_inclusion.Phase == ZwaveInclusionPhases.WaitingForDevice && previousPhase != ZwaveInclusionPhases.WaitingForDevice)
            {
                _inclusionOwnerSeenAt = _time.GetUtcNow();
            }
            if (IsInclusionOpen(previousPhase) && !IsInclusionOpen(_inclusion.Phase))
            {
                _inclusionOwner = null;
                _inclusionGeneration++;
            }
        }
        return Task.CompletedTask;
    }

    private void EndInclusion(ZwaveInclusionStatus status)
    {
        lock (_inclusionLock)
        {
            _inclusion = status;
            _inclusionOwner = null;
            _inclusionGeneration++;
        }
    }

    private static ZwaveInclusionStatus InclusionPhase(string phase) => new(phase, null, null, null, null, null, null);

    private static ZwaveJsResultEnvelope Refusal(string errorCode, string message) =>
        new(string.Empty, false, null, errorCode, message);

    private Task OnNodeValueUpdatedAsync(NodeValueUpdatedEvent evt)
    {
        if (ZWaveSecretCommandClasses.Ids.Contains(evt.Args.CommandClass))
        {
            return Task.CompletedTask;
        }

        if (evt.IsMomentary && evt.Args.CommandClass != CentralSceneCommandClass)
        {
            return Task.CompletedTask;
        }

        var state = BuildValueUpdateState(evt);

        if (!evt.IsMomentary && !IsTransientEvent(evt.Args))
        {
            var sourceId = BuildSourceId(evt.NodeId);
            _latestState[$"{sourceId}#{BuildValueId(evt.Args)}"] = state;
        }

        _client?.PublishAsync(state);
        _metrics.ValueUpdatesPublished.Add(1);
        return Task.CompletedTask;
    }

    private static bool IsForwarded(DeviceStateMessage state) =>
        state.Telemetry.TryGetValue("commandClass", out var commandClass) && commandClass is int id
        && ZWaveForwardedCommandClasses.Ids.Contains(id);

    private static bool IsTransientEvent(NodeValueDescriptor descriptor) =>
        descriptor.CommandClass == CentralSceneCommandClass;

    private const int CentralSceneCommandClass = 0x5B;

    private Task OnNodeAddedAsync(NodeAddedEvent evt)
    {
        var nodeLock = GetNodeLock(evt.NodeId);
        List<DeviceStateMessage> reseeded;
        lock (nodeLock)
        {
            if (_pendingNodeRefreshes.TryGetValue(evt.NodeId, out var pending))
            {
                pending.DeferredNode = evt.Node;
                return Task.CompletedTask;
            }
            reseeded = ApplyNodeLocked(evt.Node);
        }

        PublishNode(evt.Node, reseeded);
        if (evt.IsInclusion)
        {
            _metrics.InclusionEventsPublished.Add(1);
        }
        return Task.CompletedTask;
    }

    private List<DeviceStateMessage> ApplyNodeLocked(NodeInfo node)
    {
        _nodeGenerations.AddOrUpdate(node.NodeId, 1, static (_, generation) => generation + 1);
        _knownNodes[node.NodeId] = node;
        return ReseedNodeState(node);
    }

    private void PublishNode(NodeInfo node, List<DeviceStateMessage> reseeded)
    {
        _client?.PublishAsync(BuildDiscoveredMessage(node));
        foreach (var state in reseeded)
        {
            _client?.PublishAsync(state);
            _metrics.ValueUpdatesPublished.Add(1);
        }
    }

    private Task OnNodeInterviewCompletedAsync(int nodeId)
    {
        if (_pendingNodeRefreshes.TryGetValue(nodeId, out var pending))
        {
            pending.Completion.TrySetResult(new InterviewOutcome(Completed: true));
        }
        return Task.CompletedTask;
    }

    private Task OnNodeInterviewFailedAsync(int nodeId, bool isFinal)
    {
        if (isFinal && _pendingNodeRefreshes.TryGetValue(nodeId, out var pending))
        {
            pending.Completion.TrySetResult(new InterviewOutcome(Completed: false));
        }
        return Task.CompletedTask;
    }

    private sealed class PendingNodeRefresh
    {
        private CancellationTokenSource? _cancellationSource;
        public TaskCompletionSource<InterviewOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public NodeInfo? DeferredNode { get; set; }
        public void SetCancellationSource(CancellationTokenSource source) => _cancellationSource = source;
        public void Cancel()
        {
            try { _cancellationSource?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private sealed record InterviewOutcome(bool Completed);

    private Task OnNodeRemovedAsync(int nodeId)
    {
        var nodeLock = GetNodeLock(nodeId);
        lock (nodeLock)
        {
            _nodeGenerations.AddOrUpdate(nodeId, 1, static (_, generation) => generation + 1);
            _knownNodes.TryRemove(nodeId, out _);
            if (_pendingNodeRefreshes.TryGetValue(nodeId, out var pending))
            {
                pending.DeferredNode = null;
                pending.Cancel();
                pending.Completion.TrySetResult(new InterviewOutcome(Completed: false));
            }
        }
        var sourceId = BuildSourceId(nodeId);
        foreach (var key in _latestState.Keys.Where(k => k.StartsWith($"{sourceId}#", StringComparison.Ordinal)).ToList())
        {
            _latestState.TryRemove(key, out _);
        }

        _client?.PublishAsync(new DeviceStateMessage(
            ExternalId: sourceId,
            Telemetry: new Dictionary<string, object> { [ZWaveStateTelemetryKeys.NodeRemoved] = true },
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: Interlocked.Increment(ref _valueSequence)));
        return Task.CompletedTask;
    }

    private Task OnWebSocketDisconnectedAsync(string _)
    {
        Interlocked.Increment(ref _connectionGeneration);
        _discoveryReady = false;
        lock (_inclusionLock)
        {
            if (IsInclusionOpen(_inclusion.Phase))
            {
                _inclusion = InclusionPhase(ZwaveInclusionPhases.Failed) with
                {
                    Message = "The zwave-js session dropped during inclusion.",
                };
                _inclusionOwner = null;
                _inclusionGeneration++;
            }
        }
        foreach (var pending in _pendingNodeRefreshes.Values)
        {
            pending.Cancel();
            pending.Completion.TrySetResult(new InterviewOutcome(Completed: false));
        }
        PublishHealthIfChanged();
        WakeAdapterLoop();
        return Task.CompletedTask;
    }

    private void WakeAdapterLoop()
    {
        try { _loopWake.Release(); }
        catch (SemaphoreFullException) { }
    }

    private object GetNodeLock(int nodeId) => _nodeLocks.GetOrAdd(nodeId, static _ => new object());

    private DeviceStateMessage BuildValueUpdateState(NodeValueUpdatedEvent evt) =>
        BuildValueState(evt.NodeId, evt.Args.CommandClass, evt.Args.CommandClassName, evt.Args.Property,
            evt.Args.PropertyKey, evt.Args.Endpoint, evt.Args.PropertyKeyName, evt.Args.NewValue);

    private DeviceStateMessage BuildValueState(
        int nodeId, int commandClass, string commandClassName, string property,
        string? propertyKey, int? endpoint, string? propertyKeyName, object? value)
    {
        var seq = Interlocked.Increment(ref _valueSequence);
        var telemetry = new Dictionary<string, object>
        {
            ["commandClassName"] = commandClassName,
            ["commandClass"] = commandClass,
            ["property"] = property,
        };
        AddIfNotNull(telemetry, "endpoint", endpoint);
        AddIfNotNull(telemetry, "propertyKey", propertyKey);
        AddIfNotNull(telemetry, "propertyKeyName", propertyKeyName);
        AddIfNotNull(telemetry, "value", value);

        return new DeviceStateMessage(
            ExternalId: BuildSourceId(nodeId),
            Telemetry: telemetry,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: seq);
    }

    private void MarkReseedFloor() => Volatile.Write(ref _reseedFloor, Interlocked.Read(ref _valueSequence));

    private List<DeviceStateMessage> ReseedNodeState(NodeInfo node)
    {
        var floor = Volatile.Read(ref _reseedFloor);
        var prefix = $"{BuildSourceId(node.NodeId)}#";
        var fresh = new Dictionary<string, NodeValueInfo>();
        foreach (var v in node.Values ?? [])
        {
            if (v.Value is null || v.CommandClass == CentralSceneCommandClass
                || ZWaveSecretCommandClasses.Ids.Contains(v.CommandClass)) continue;
            fresh[prefix + BuildValueId(v.CommandClass, v.Property, v.PropertyKey, v.Endpoint)] = v;
        }

        foreach (var key in _latestState.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
        {
            if (!fresh.ContainsKey(key) && _latestState.TryGetValue(key, out var gone) && gone.SequenceNumber <= floor)
            {
                _latestState.TryRemove(new KeyValuePair<string, DeviceStateMessage>(key, gone));
            }
        }

        var changed = new List<DeviceStateMessage>();
        foreach (var (key, v) in fresh)
        {
            var hasCached = _latestState.TryGetValue(key, out var cached);
            if (hasCached && (cached!.SequenceNumber > floor || SameValue(cached, v.Value))) continue;

            var state = BuildValueState(node.NodeId, v.CommandClass, v.CommandClassName, v.Property,
                v.PropertyKey, v.Endpoint, v.PropertyKeyName, v.Value);
            if (hasCached ? _latestState.TryUpdate(key, state, cached!) : _latestState.TryAdd(key, state))
            {
                changed.Add(state);
            }
        }
        return changed;
    }

    private static bool SameValue(DeviceStateMessage cached, object? value) =>
        cached.Telemetry.TryGetValue("value", out var current)
        && JsonSerializer.Serialize(current, ZWaveAdapterJson.Default.Object) == JsonSerializer.Serialize(value, ZWaveAdapterJson.Default.Object);

    private DiscoveredDeviceMessage BuildDiscoveredMessage(NodeInfo node)
    {
        var values = BuildValueDescriptors(node);

        var metadata = new Dictionary<string, object>
        {
            [ZWaveDiscoveryMetadataKeys.NodeId] = node.NodeId,
        };
        AddIfNotNull(metadata, ZWaveDiscoveryMetadataKeys.ProductType, node.ProductType);
        AddIfNotNull(metadata, ZWaveDiscoveryMetadataKeys.DeviceClass, node.DeviceClass);
        if (values is not null)
        {
            metadata[ZWaveDiscoveryMetadataKeys.Values] = JsonSerializer.Serialize(values, ZWaveAdapterJson.Default.ListZwaveNodeValueDescriptor);
        }

        return new DiscoveredDeviceMessage(
            ExternalId: BuildSourceId(node.NodeId),
            Vendor: node.Manufacturer ?? "Z-Wave",
            ProductId: node.ProductId,
            Model: node.Label,
            FriendlyName: BuildFriendlyName(node),
            Capabilities: null,
            Metadata: metadata);
    }

    internal void PublishHealthIfChanged()
    {
        var health = BuildHealth();
        lock (_healthLock)
        {
            if (_lastPublishedHealth is not null && HealthEquivalent(_lastPublishedHealth, health))
            {
                return;
            }

            _lastPublishedHealth = health;
        }

        _client?.PublishAsync(health);
    }

    private AdapterHealthMessage BuildHealth()
    {
        var status = _health.IsHealthy && _wsClient.IsConnected && _discoveryReady
            ? AdapterStatus.Online
            : AdapterStatus.Degraded;

        return new AdapterHealthMessage(
            AdapterType: ZWaveAdapterType.Value,
            InstanceId: _options.EffectiveInstanceId,
            Status: status,
            Version: ProtocolConstants.Version,
            Capabilities: ["input"],
            LastErrorMessage: _health.LastError,
            Timestamp: DateTimeOffset.UtcNow,
            Metadata: new Dictionary<string, string>
            {
                ["networkKeysConfigured"] = _options.NetworkKeysConfigured ? "true" : "false",
                ["zwaveJsServerProcessRunning"] = _health.IsHealthy ? "true" : "false",
                ["webSocketConnected"] = _wsClient.IsConnected ? "true" : "false",
                ["subprocessCrashLooping"] = _health.IsCrashLooping ? "true" : "false",
                ["reconnectAttempts"] = _health.RestartCount.ToString(CultureInfo.InvariantCulture),
            });
    }

    private static bool HealthEquivalent(AdapterHealthMessage a, AdapterHealthMessage b) =>
        a.Status == b.Status &&
        a.LastErrorMessage == b.LastErrorMessage &&
        MetadataValue(a, "webSocketConnected") == MetadataValue(b, "webSocketConnected") &&
        MetadataValue(a, "zwaveJsServerProcessRunning") == MetadataValue(b, "zwaveJsServerProcessRunning") &&
        MetadataValue(a, "subprocessCrashLooping") == MetadataValue(b, "subprocessCrashLooping") &&
        MetadataValue(a, "networkKeysConfigured") == MetadataValue(b, "networkKeysConfigured");

    private static string? MetadataValue(AdapterHealthMessage m, string key) =>
        m.Metadata is not null && m.Metadata.TryGetValue(key, out var v) ? v : null;

    internal WorkloadSessionOptions BuildSessionOptions()
    {
        if (string.IsNullOrWhiteSpace(_options.GatewayUrl))
        {
            throw new InvalidOperationException(
                "REEVE_GATEWAY_URL is not configured. The Z-Wave adapter needs the workload gateway URL " +
                "(ws:// or wss://) to open its session; refusing to start with a bogus placeholder that would " +
                "loop forever against an unreachable host. Set REEVE_GATEWAY_URL (from bootstrap:gatewayUrl).");
        }

        if (!Uri.TryCreate(_options.GatewayUrl, UriKind.Absolute, out var gatewayUrl)
            || (gatewayUrl.Scheme != "ws" && gatewayUrl.Scheme != "wss"))
        {
            throw new InvalidOperationException(
                $"REEVE_GATEWAY_URL '{_options.GatewayUrl}' is not a valid absolute ws:// or wss:// URL.");
        }

        return new WorkloadSessionOptions
        {
            GatewayUrl = gatewayUrl,
            WorkloadToken = _options.WorkloadToken,
            InstanceId = _options.EffectiveInstanceId,
            AppVersion = _options.AppVersion,
            SpecHash = _options.SpecHash,
            ApiSchema = _options.ApiSchema,
            Protocol = new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version)
        };
    }

    private string ReadWorkloadToken()
    {
        var live = Environment.GetEnvironmentVariable(WorkloadSessionOptions.EnvVars.WorkloadToken);
        return string.IsNullOrWhiteSpace(live) ? _options.WorkloadToken : live;
    }

    private string BuildSourceId(int nodeId) => $"{_options.EffectiveInstanceId}:{nodeId}";

    private static string BuildFriendlyName(NodeInfo node)
    {
        if (!string.IsNullOrWhiteSpace(node.Label)) return node.Label!;
        if (!string.IsNullOrWhiteSpace(node.Manufacturer)) return $"{node.Manufacturer} Node {node.NodeId}";
        return $"Z-Wave Node {node.NodeId}";
    }

    private static string BuildValueId(NodeValueDescriptor descriptor) =>
        BuildValueId(descriptor.CommandClass, descriptor.Property, descriptor.PropertyKey, descriptor.Endpoint);

    private static string BuildValueId(int commandClass, string property, string? propertyKey, int? endpoint)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("cc").Append(commandClass).Append('_');
        sb.Append(property);
        if (propertyKey is not null)
        {
            sb.Append('_').Append(propertyKey);
        }
        if (endpoint.HasValue)
        {
            sb.Append("_ep").Append(endpoint.Value);
        }
        return sb.ToString();
    }

    private static void AddIfNotNull(IDictionary<string, object> map, string key, object? value)
    {
        if (value is not null)
        {
            map[key] = value;
        }
    }

    private static T? Deserialize<T>(string? payloadJson, JsonTypeInfo<T> typeInfo) where T : class =>
        string.IsNullOrWhiteSpace(payloadJson) ? null : JsonSerializer.Deserialize(payloadJson, typeInfo);

    private static AdapterCommandResponse Fail(Guid correlationId, string errorCode, string errorMessage) =>
        new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: errorMessage);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _wsClient.DisconnectAsync(cancellationToken);
        await _supervisor.StopAsync(cancellationToken);
    }
}
