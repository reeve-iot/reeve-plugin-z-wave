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
    private readonly ConcurrentDictionary<string, string> _units = new();
    private readonly ConcurrentDictionary<int, byte> _deadNodes = new();
    private readonly ConcurrentDictionary<int, byte> _nodesAwaitingContact = new();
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
    private static readonly TimeSpan InclusionStopTimeout = TimeSpan.FromSeconds(5);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _stopping;
    private volatile bool _inclusionLeftOpen;
    private TaskCompletionSource _loopWake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly object _healthLock = new();
    private AdapterHealthMessage? _lastPublishedHealth;
    private ControllerStatus? _controllerStatus;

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
        _health.Changed += WakeAdapterLoop;
        _wsClient.NodeReachabilityChanged += OnNodeReachabilityChangedAsync;
        _wsClient.NodeValueUnitReported += OnNodeValueUnitReportedAsync;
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
                        await EndInclusionLeftOpenAsync();
                        _discoveryReady = true;
                        _logger.LogInformation("WebSocket connected to zwave-js-server on port {Port}", _options.ZwaveJsServerPort);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(ex, "Failed to connect WebSocket to zwave-js-server");
                        await _wsClient.DisconnectAsync(CancellationToken.None);
                        DiscardLoopWake();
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

            if (!await WaitForWakeAsync(delay, stoppingToken)) break;
        }
    }

    private async Task<bool> WaitForWakeAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        try
        {
            await Volatile.Read(ref _loopWake).Task.WaitAsync(delay, _time, stoppingToken);
            DiscardLoopWake();
        }
        catch (TimeoutException)
        {
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        return true;
    }

    private void DiscardLoopWake() =>
        Volatile.Write(ref _loopWake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    internal void AttachClientForTest(WorkloadSessionClient client) => _client = client;
    internal void SetDiscoveryReadyForTest() => _discoveryReady = true;

    public ValueTask<SnapshotPayload> BuildSnapshotAsync(CancellationToken cancellationToken)
    {
        var devices = _knownNodes.Values
            .Select(BuildDiscoveredMessage)
            .ToList();
        var states = _latestState.Values.Where(IsForwarded).OrderBy(state => state.SequenceNumber).ToList();
        ControllerStatus? controller;
        lock (_healthLock)
        {
            controller = _controllerStatus;
        }
        states.AddRange(_knownNodes.Keys.Union(_nodesAwaitingContact.Keys)
            .Select(nodeId => (NodeId: nodeId, Reachable: controller is not { Ready: false } && !_deadNodes.ContainsKey(nodeId)))
            .Where(node => !node.Reachable || !_nodesAwaitingContact.ContainsKey(node.NodeId))
            .Select(node => BuildReachabilityState(node.NodeId, node.Reachable)));
        if (controller is not null) states.Add(BuildControllerState(controller));
        return ValueTask.FromResult(new SnapshotPayload(devices, states));
    }

    public async ValueTask<AdapterCommandResponse> HandleCommandAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        try
        {
            return command.CommandKind switch
            {
                SetValueCommandKind => await HandleSetValueAsync(command, cancellationToken),
                ControlCommandKind => await HandleControlAsync(command, cancellationToken),
                _ => Fail(command.CorrelationId, "unknown_command", $"Command kind '{command.CommandKind}' not supported"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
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

    private async Task<AdapterCommandResponse> HandleSetValueAsync(AdapterCommand command, CancellationToken cancellationToken)
    {
        var cmd = Deserialize(command.PayloadJson, ZWaveAdapterJson.Default.ZwaveCommandEnvelope);
        if (cmd is null)
        {
            return Fail(command.CorrelationId, "invalid_payload", "set_value command payload was empty or malformed");
        }

        if (!_wsClient.IsConnected)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.ZwaveJsServerNotReady, DescribeUnavailableController());
        }

        var args = new NodeSetValueArgs(
            NodeId: cmd.NodeId,
            ValueId: new NodeValueId(cmd.CommandClass, cmd.Property, cmd.Endpoint, cmd.PropertyKey),
            Value: cmd.Value);

        ZwaveJsResultEnvelope result;
        try
        {
            result = await _wsClient.NodeSetValueAsync(args, cancellationToken);
        }
        catch (ZwaveJsProtocolException ex) when (ex.ErrorCode == ZwaveErrorCodes.CommandTimedOut)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.CommandTimedOut,
                $"Node {cmd.NodeId} did not answer in time. A sleeping device can still take the command when it wakes up.");
        }
        catch (ZwaveJsProtocolException ex) when (ex.ErrorCode == ZwaveJsWebSocketClient.DisconnectedErrorCode)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                $"The connection to zwave-js was lost before node {cmd.NodeId} answered. The command may still have been carried out.");
        }
        if (result.Success && ZwaveJsSetValueStatus.RefusalOf(result) is { } refusal)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.SetValueFailed,
                $"Node {cmd.NodeId} did not take {cmd.CommandClassName} {cmd.Property}: {refusal}");
        }
        return ResponseTo(command, result);
    }

    private static AdapterCommandResponse ResponseTo(AdapterCommand command, ZwaveJsResultEnvelope result) =>
        result.Success
            ? new AdapterCommandResponse(command.CorrelationId, true, result.ErrorCode, result.Message)
            : new AdapterCommandResponse(command.CorrelationId, false, result.ErrorCode,
                string.IsNullOrWhiteSpace(result.Message) ? WithoutMessage(result.ErrorCode) : result.Message);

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

        if (!_wsClient.IsConnected)
        {
            return Fail(command.CorrelationId, ZwaveErrorCodes.ZwaveJsServerNotReady, DescribeUnavailableController());
        }

        var result = cmd.Action.ToLowerInvariant() switch
        {
            "begin_inclusion" => await BeginInclusionAsync(cmd),
            "stop_inclusion" => await StopInclusionAsync(cmd),
            "grant_security_classes" => await GrantSecurityClassesAsync(cmd),
            "validate_dsk_and_enter_pin" => await ValidateDskAndEnterPinAsync(cmd),
            _ => new ZwaveJsResultEnvelope(string.Empty, false, null, "unknown_action", $"Action '{cmd.Action}' not supported"),
        };

        return ResponseTo(command, result);
    }

    private string DescribeUnavailableController()
    {
        ControllerStatus? controller;
        lock (_healthLock)
        {
            controller = _controllerStatus;
        }
        return $"The Z-Wave controller is not available. {_health.LastError ?? controller?.Error ?? "zwave-js-server is starting."}";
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

        NodeInfo? committed = null;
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

            var read = await _wsClient.ReadNodeAsync(nodeId, node =>
            {
                lock (nodeLock)
                {
                    if (timeout.IsCancellationRequested ||
                        _nodeGenerations.GetValueOrDefault(nodeId) != nodeGeneration ||
                        Volatile.Read(ref _connectionGeneration) != connectionGeneration ||
                        !_knownNodes.ContainsKey(nodeId))
                    {
                        return;
                    }
                    _pendingNodeRefreshes.TryRemove(new KeyValuePair<int, PendingNodeRefresh>(nodeId, pending));
                    PublishNode(node, ApplyNodeLocked(node));
                    committed = node;
                }
            }, timeout.Token);
            if (!read)
            {
                return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                    $"Current node information for Z-Wave node {nodeId} is unavailable after interview.");
            }
            if (committed is null)
            {
                return Fail(correlationId, ZwaveErrorCodes.ZwaveJsServerNotReady,
                    $"Z-Wave node {nodeId} changed ownership or was removed during refresh.");
            }
            return new AdapterCommandResponse(correlationId, true, null, null,
                JsonSerializer.Serialize(BuildDiscoveryEnvelope(committed), ZWaveAdapterJson.Default.ZwaveDiscoveryEnvelope));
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
            lock (nodeLock)
            {
                _pendingNodeRefreshes.TryRemove(new KeyValuePair<int, PendingNodeRefresh>(nodeId, pending));
                if (committed is null && pending.DeferredNode is { } node &&
                    pending.Completion.Task is { IsCompletedSuccessfully: true, Result.Completed: true } &&
                    Volatile.Read(ref _connectionGeneration) == connectionGeneration)
                {
                    PublishNode(node, ApplyNodeLocked(node));
                }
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
                var valueKey = $"{sourceId}#{BuildValueId(v.CommandClass, v.Property, v.PropertyKey, v.Endpoint)}";
                var current = _latestState.TryGetValue(valueKey, out var latest)
                    ? (latest.Telemetry.TryGetValue("value", out var reported) ? reported : null)
                    : v.Value;
                return new ZwaveNodeValueDescriptor(
                    v.CommandClassName, v.CommandClass, v.Endpoint, v.Property, v.PropertyKey, v.Label, _units.GetValueOrDefault(valueKey), v.Writeable, current,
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

        if (!_discoveryReady)
        {
            return Refusal(ZwaveErrorCodes.ZwaveJsServerNotReady, DescribeUnavailableController());
        }
        if (!TryClaimInclusion(cmd.FlowId, out var generation))
        {
            return InclusionAlreadyRunning();
        }

        ZwaveJsResultEnvelope result;
        try
        {
            result = await SendInclusionCommandAsync(() => _wsClient.BeginInclusionAsync(new BeginInclusionArgs(new InclusionOptions(strategy)), _shutdown.Token));
        }
        catch
        {
            EndInclusion(generation, InclusionPhase(ZwaveInclusionPhases.Idle));
            if (!await TryStopOnControllerAsync()) TrackInclusionLeftOpen();
            throw;
        }
        var controllerRefused = ControllerDeclined(result);
        if (result.Success && !controllerRefused) return result;

        EndInclusion(generation, InclusionPhase(ZwaveInclusionPhases.Idle));
        return controllerRefused
            ? Refusal(ZwaveErrorCodes.ZwaveJsServerNotReady,
                "The controller did not start inclusion; it may be busy with another network operation.")
            : result;
    }

    private async Task<ZwaveJsResultEnvelope> SendInclusionCommandAsync(Func<Task<ZwaveJsResultEnvelope>> send)
    {
        await _inclusionCommand.WaitAsync(_shutdown.Token);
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

        await RefusePendingBootstrapRequestAsync(interruptedPhase);
        try
        {
            var stopped = await SendInclusionCommandAsync(() => _wsClient.StopInclusionAsync(_shutdown.Token));
            if (!stopped.Success) TrackInclusionLeftOpen();
            return stopped;
        }
        catch
        {
            TrackInclusionLeftOpen();
            throw;
        }
    }

    private async Task EndInclusionLeftOpenAsync()
    {
        if (!_inclusionLeftOpen) return;
        if (!await TryStopOnControllerAsync())
        {
            TrackInclusionLeftOpen();
            return;
        }
        _inclusionLeftOpen = false;
        lock (_inclusionLock)
        {
            if (!IsInclusionOpen(_inclusion.Phase)) return;
            _inclusion = InclusionPhase(ZwaveInclusionPhases.Idle);
            _inclusionOwner = null;
            _inclusionGeneration++;
        }
    }

    private void TrackInclusionLeftOpen() => TryClaimInclusion(flowId: null, out _);

    private async Task RefusePendingBootstrapRequestAsync(string phase)
    {
        try
        {
            if (phase == ZwaveInclusionPhases.GrantSecurityClasses)
            {
                await _wsClient.SendCommandAsync("controller.grant_security_classes",
                    new GrantSecurityClassesArgs(new InclusionGrant([], false)), _shutdown.Token);
            }
            else if (phase == ZwaveInclusionPhases.ValidateDsk)
            {
                await _wsClient.SendCommandAsync("controller.validate_dsk_and_enter_pin",
                    new ValidateDskAndEnterPinArgs(string.Empty), _shutdown.Token);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not refuse the pending {Phase} request before stopping inclusion", phase);
        }
    }

    private async Task<bool> TryStopOnControllerAsync()
    {
        try
        {
            var stopped = await SendInclusionCommandAsync(() => _wsClient.StopInclusionAsync(_shutdown.Token));
            if (stopped.Success) return true;
            _logger.LogWarning("The controller could not be taken out of inclusion mode: {Error}", stopped.Message ?? stopped.ErrorCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The controller could not be taken out of inclusion mode");
        }
        return false;
    }

    private const string ForeignFlowMessage = "Inclusion on the controller belongs to another flow.";

    private bool TryClaimInclusion(string? flowId, out long generation)
    {
        lock (_inclusionLock)
        {
            generation = _inclusionGeneration;
            if (_stopping || IsInclusionOpen(_inclusion.Phase)) return false;

            _inclusion = InclusionPhase(ZwaveInclusionPhases.WaitingForDevice);
            _inclusionOwner = flowId;
            _inclusionOwnerSeenAt = _time.GetUtcNow();
            generation = ++_inclusionGeneration;
        }

        _ = EndInclusionWhenAbandonedAsync(generation);
        return true;
    }

    private async Task EndInclusionWhenAbandonedAsync(long generation)
    {
        try
        {
            while (true)
            {
                var remaining = RemainingLease(generation);
                if (remaining is null) return;
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining.Value, _time, _shutdown.Token);
                    continue;
                }

                _logger.LogWarning("Ending an inclusion whose flow has not polled for {LeaseSeconds} s", InclusionLease.TotalSeconds);
                if (!await TryStopOnControllerAsync())
                {
                    await Task.Delay(InclusionLease, _time, _shutdown.Token);
                    continue;
                }
                EndInclusion(generation, InclusionPhase(ZwaveInclusionPhases.Failed) with
                {
                    Message = "Inclusion ended because its action stopped waiting for the device.",
                }, onlyIn: ZwaveInclusionPhases.WaitingForDevice);
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    private TimeSpan? RemainingLease(long generation)
    {
        lock (_inclusionLock)
        {
            if (_inclusionGeneration != generation) return null;
            return _inclusion.Phase == ZwaveInclusionPhases.WaitingForDevice
                ? _inclusionOwnerSeenAt + InclusionLease - _time.GetUtcNow()
                : InclusionLease;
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
            _shutdown.Token);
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
            new ValidateDskAndEnterPinArgs(cmd.Pin), _shutdown.Token);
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
            if (_inclusion.Phase != previousPhase) _logger.LogInformation("Inclusion moved to {Phase}", _inclusion.Phase);
            if (IsInclusionOpen(previousPhase) && !IsInclusionOpen(_inclusion.Phase))
            {
                _inclusionOwner = null;
                _inclusionGeneration++;
            }
        }
        return Task.CompletedTask;
    }

    private void EndInclusion(long generation, ZwaveInclusionStatus status, string? onlyIn = null)
    {
        lock (_inclusionLock)
        {
            if (_inclusionGeneration != generation || (onlyIn is not null && _inclusion.Phase != onlyIn)) return;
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
        if (evt.Node.AwaitsContact)
        {
            KeepUntilContact(evt.Node);
            return Task.CompletedTask;
        }

        lock (GetNodeLock(evt.NodeId))
        {
            if (_pendingNodeRefreshes.TryGetValue(evt.NodeId, out var pending))
            {
                pending.DeferredNode = evt.Node;
                return Task.CompletedTask;
            }
            PublishNode(evt.Node, ApplyNodeLocked(evt.Node));
        }

        if (evt.IsInclusion)
        {
            _metrics.InclusionEventsPublished.Add(1);
        }
        return Task.CompletedTask;
    }

    private void KeepUntilContact(NodeInfo node)
    {
        lock (GetNodeLock(node.NodeId))
        {
            _nodesAwaitingContact[node.NodeId] = 0;
            if (node.IsDead)
            {
                _deadNodes[node.NodeId] = 0;
                WarnAboutUndescribedNode(node.NodeId);
                _client?.PublishAsync(BuildReachabilityState(node.NodeId, reachable: false));
            }
            else
            {
                _deadNodes.TryRemove(node.NodeId, out _);
            }
        }
    }

    private List<DeviceStateMessage> ApplyNodeLocked(NodeInfo node)
    {
        _nodeGenerations.AddOrUpdate(node.NodeId, 1, static (_, generation) => generation + 1);
        _knownNodes[node.NodeId] = node;
        _nodesAwaitingContact.TryRemove(node.NodeId, out _);
        if (node.IsDead) _deadNodes[node.NodeId] = 0;
        else _deadNodes.TryRemove(node.NodeId, out _);
        RecordUnits(node);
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
        _client?.PublishAsync(BuildReachabilityState(node.NodeId, !_deadNodes.ContainsKey(node.NodeId)));
    }

    private void RecordUnits(NodeInfo node)
    {
        foreach (var value in node.Values ?? [])
        {
            RecordUnit($"{BuildSourceId(node.NodeId)}#{BuildValueId(value.CommandClass, value.Property, value.PropertyKey, value.Endpoint)}", value.Unit);
        }
    }

    private bool RecordUnit(string valueKey, string? unit)
    {
        if (_units.GetValueOrDefault(valueKey) == unit) return false;
        if (unit is null) _units.TryRemove(valueKey, out _);
        else _units[valueKey] = unit;
        return true;
    }

    private Task OnNodeValueUnitReportedAsync(NodeValueUnitEvent evt)
    {
        var changed = RecordUnit($"{BuildSourceId(evt.NodeId)}#{BuildValueId(evt.CommandClass, evt.Property, evt.PropertyKey, evt.Endpoint)}", evt.Unit);
        if (changed && ZWaveForwardedCommandClasses.Ids.Contains(evt.CommandClass) && _knownNodes.TryGetValue(evt.NodeId, out var node))
        {
            _client?.PublishAsync(BuildDiscoveredMessage(node));
        }
        return Task.CompletedTask;
    }

    private Task OnNodeReachabilityChangedAsync(int nodeId, bool reachable)
    {
        if (reachable) _deadNodes.TryRemove(nodeId, out _);
        else _deadNodes[nodeId] = 0;
        if (!reachable) WarnAboutUndescribedNode(nodeId);
        if (_knownNodes.ContainsKey(nodeId) || _nodesAwaitingContact.ContainsKey(nodeId)) _client?.PublishAsync(BuildReachabilityState(nodeId, reachable));
        return Task.CompletedTask;
    }

    private void WarnAboutUndescribedNode(int nodeId)
    {
        if (_knownNodes.ContainsKey(nodeId) || !_nodesAwaitingContact.ContainsKey(nodeId)) return;

        _logger.LogWarning(
            "Z-Wave node {NodeId} is dead: it has not answered since zwave-js started. Reeve gets its description when it answers, and a device that Reeve does not know yet appears only then",
            nodeId);
    }

    private DeviceStateMessage BuildReachabilityState(int nodeId, bool reachable) =>
        BuildStatusState(BuildSourceId(nodeId), new Dictionary<string, object> { [ZWaveStateTelemetryKeys.NodeReachable] = reachable });

    private DeviceStateMessage BuildControllerState(ControllerStatus controller)
    {
        var telemetry = new Dictionary<string, object> { [ZWaveStateTelemetryKeys.ControllerReady] = controller.Ready };
        AddIfNotNull(telemetry, ZWaveStateTelemetryKeys.ControllerError, controller.Error);
        return BuildStatusState(ZWaveStateExternalIds.ControllerOf(_options.EffectiveInstanceId), telemetry);
    }

    private DeviceStateMessage BuildStatusState(string externalId, Dictionary<string, object> telemetry) =>
        new(externalId, telemetry, Timestamp: DateTimeOffset.UtcNow, SequenceNumber: Interlocked.Increment(ref _valueSequence));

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
        foreach (var key in _units.Keys.Where(k => k.StartsWith($"{sourceId}#", StringComparison.Ordinal)).ToList())
        {
            _units.TryRemove(key, out _);
        }
        _deadNodes.TryRemove(nodeId, out _);
        _nodesAwaitingContact.TryRemove(nodeId, out _);

        _client?.PublishAsync(BuildStatusState(sourceId, new Dictionary<string, object> { [ZWaveStateTelemetryKeys.NodeRemoved] = true }));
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
                _inclusionLeftOpen = true;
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

    private void WakeAdapterLoop() => Volatile.Read(ref _loopWake).TrySetResult();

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
        AddIfNotNull(telemetry, "unit", _units.GetValueOrDefault($"{BuildSourceId(nodeId)}#{BuildValueId(commandClass, property, propertyKey, endpoint)}"));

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
            if (hasCached && (cached!.SequenceNumber > floor || SameValue(cached, v))) continue;

            var state = BuildValueState(node.NodeId, v.CommandClass, v.CommandClassName, v.Property,
                v.PropertyKey, v.Endpoint, v.PropertyKeyName, v.Value);
            if (hasCached ? _latestState.TryUpdate(key, state, cached!) : _latestState.TryAdd(key, state))
            {
                changed.Add(state);
            }
        }
        return changed;
    }

    private static bool SameValue(DeviceStateMessage cached, NodeValueInfo fresh) =>
        cached.Telemetry.TryGetValue("value", out var current)
        && JsonSerializer.Serialize(current, ZWaveAdapterJson.Default.Object) == JsonSerializer.Serialize(fresh.Value, ZWaveAdapterJson.Default.Object)
        && Equals(cached.Telemetry.TryGetValue("unit", out var unit) ? unit : null, fresh.Unit);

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
        PublishControllerStatusIfChanged(health.Status == AdapterStatus.Online);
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

    private void PublishControllerStatusIfChanged(bool ready)
    {
        ControllerStatus status;
        lock (_healthLock)
        {
            if (!ready && _controllerStatus is null && _health.LastError is null) return;

            status = ready
                ? new ControllerStatus(true, null)
                : new ControllerStatus(false, _health.LastError ?? _controllerStatus?.Error ?? "The connection to zwave-js-server was lost. The adapter is restoring it.");
            if (status == _controllerStatus) return;
            _controllerStatus = status;
        }
        _client?.PublishAsync(BuildControllerState(status));
    }

    private sealed record ControllerStatus(bool Ready, string? Error);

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
        new(correlationId, Success: false, ErrorCode: errorCode, ErrorMessage: string.IsNullOrWhiteSpace(errorMessage) ? WithoutMessage(errorCode) : errorMessage);

    private static string WithoutMessage(string? errorCode) => $"zwave-js refused the command without a message ({errorCode ?? "no error code"}).";

    private async Task EndInclusionBeforeStoppingAsync()
    {
        string phase;
        lock (_inclusionLock)
        {
            _stopping = true;
            phase = _inclusion.Phase;
        }
        if (!IsInclusionOpen(phase) && _inclusionCommand.CurrentCount > 0) return;

        _shutdown.CancelAfter(InclusionStopTimeout);
        await RefusePendingBootstrapRequestAsync(phase);
        await TryStopOnControllerAsync();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await EndInclusionBeforeStoppingAsync();
        await _shutdown.CancelAsync();
        await base.StopAsync(cancellationToken);
        await _wsClient.DisconnectAsync(cancellationToken);
        await _supervisor.StopAsync(cancellationToken);
    }
}
