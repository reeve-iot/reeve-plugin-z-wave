using System.Globalization;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Adapters.ZWave;

public sealed class ZwaveJsWebSocketClient : IZwaveJsWebSocketClient
{
    private static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(15);

    private readonly ILogger<ZwaveJsWebSocketClient> _logger;
    private readonly ZWaveMetrics _metrics;
    private readonly ConcurrentDictionary<string, PendingAnswer> _pending = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private ClientWebSocket? _socket;
    private CancellationTokenSource? _receiveCts;
    private Task? _receiveLoop;
    private long _messageCounter;

    private sealed record PendingAnswer(Func<ZwaveJsResultEnvelope, Task>? ApplyInMessageOrder)
    {
        public TaskCompletionSource<ZwaveJsResultEnvelope> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public ZwaveJsWebSocketClient(ILogger<ZwaveJsWebSocketClient> logger, ZWaveMetrics metrics)
    {
        _logger = logger;
        _metrics = metrics;
    }

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public event Func<NodeValueUpdatedEvent, Task>? NodeValueUpdated;
    public event Func<NodeAddedEvent, Task>? NodeAdded;
    public event Func<ZwaveJsInclusionEvent, Task>? InclusionProgress;
    public event Func<int, Task>? NodeRemoved;
    public event Func<int, Task>? NodeInterviewCompleted;
    public event Func<int, bool, Task>? NodeInterviewFailed;
    public event Func<int, bool, Task>? NodeReachabilityChanged;
    public event Func<NodeValueUnitEvent, Task>? NodeValueUnitReported;
    public event Func<string, Task>? Disconnected;

    public async Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        await DisconnectAsync(cancellationToken);
        _socket = new ClientWebSocket();
        await _socket.ConnectAsync(endpoint, cancellationToken);
        var socket = _socket;
        _receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var receiveToken = _receiveCts.Token;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(socket, receiveToken), receiveToken);
        _metrics.ReconnectAttempts.Add(1);
    }

    internal static TimeSpan CloseTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public async Task DisconnectAsync(CancellationToken cancellationToken)
    {
        var socket = _socket;
        var receiveCts = _receiveCts;
        var receiveLoop = _receiveLoop;
        _socket = null;
        _receiveCts = null;
        _receiveLoop = null;

        if (socket is { State: WebSocketState.Open })
        {
            using var closeTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            closeTimeout.CancelAfter(CloseTimeout);
            try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "shutdown", closeTimeout.Token); }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        socket?.Abort();

        if (receiveCts is not null)
        {
            await receiveCts.CancelAsync();
        }

        if (receiveLoop is not null)
        {
            try { await receiveLoop.WaitAsync(CloseTimeout, CancellationToken.None); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }

        FailPending("disconnected by the adapter");
        socket?.Dispose();
        receiveCts?.Dispose();
    }

    public Task SetApiSchemaAsync(CancellationToken cancellationToken) =>
        SendCommandAsync("set_api_schema", new SetApiSchemaArgs(ZwaveJsProtocol.SchemaVersion), cancellationToken);

    public Task StartListeningAsync(CancellationToken cancellationToken) =>
        SendCommandAsync("start_listening", new StartListeningArgs(), cancellationToken, DefaultCommandTimeout, SeedFromStartListeningAsync);

    internal async Task SeedFromStartListeningAsync(ZwaveJsResultEnvelope result)
    {
        if (NodeAdded is null || result.Result is not JsonObject resultObj) return;

        if (resultObj["state"] is not JsonObject stateObj || stateObj["nodes"] is not JsonArray nodes) return;

        foreach (var n in nodes)
        {
            if (n is not JsonObject nodeObj) continue;
            var info = ParseNodeInfo(nodeObj);
            if (info is null) continue;
            await NodeAdded.Invoke(new NodeAddedEvent(info.NodeId, info, IsInclusion: false));
        }
    }

    public Task<ZwaveJsResultEnvelope> NodeSetValueAsync(NodeSetValueArgs args, CancellationToken cancellationToken) =>
        SendCommandAsync("node.set_value", args, cancellationToken);

    public Task<ZwaveJsResultEnvelope> RefreshInfoAsync(int nodeId, CancellationToken cancellationToken) =>
        SendCommandAsync("node.refresh_info", new NodeRefreshInfoArgs(nodeId), cancellationToken, TimeSpan.FromSeconds(120));

    public async Task<bool> ReadNodeAsync(int nodeId, Action<NodeInfo> applyInMessageOrder, CancellationToken cancellationToken)
    {
        var found = false;
        await SendCommandAsync("start_listening", new StartListeningArgs(), cancellationToken, TimeSpan.FromSeconds(120), result =>
        {
            if (NodeIn(result, nodeId) is { } node)
            {
                applyInMessageOrder(node);
                found = true;
            }
            return Task.CompletedTask;
        });
        return found;
    }

    private static NodeInfo? NodeIn(ZwaveJsResultEnvelope result, int nodeId)
    {
        if (!result.Success || result.Result is not JsonObject resultObj ||
            resultObj["state"] is not JsonObject stateObj || stateObj["nodes"] is not JsonArray nodes)
        {
            return null;
        }

        foreach (var item in nodes)
        {
            if (item is not JsonObject nodeObj || nodeObj["nodeId"]?.GetValue<int>() != nodeId) continue;
            return ParseNodeInfo(nodeObj);
        }
        return null;
    }

    public Task<ZwaveJsResultEnvelope> BeginInclusionAsync(BeginInclusionArgs args, CancellationToken cancellationToken) =>
        SendCommandAsync("controller.begin_inclusion", args, cancellationToken);

    public Task<ZwaveJsResultEnvelope> StopInclusionAsync(CancellationToken cancellationToken) =>
        SendCommandAsync("controller.stop_inclusion", null, cancellationToken);

    public Task<ZwaveJsResultEnvelope> SendCommandAsync(string command, object? args, CancellationToken cancellationToken) =>
        SendCommandAsync(command, args, cancellationToken, DefaultCommandTimeout);

    private async Task<ZwaveJsResultEnvelope> SendCommandAsync(
        string command, object? args, CancellationToken cancellationToken, TimeSpan timeout,
        Func<ZwaveJsResultEnvelope, Task>? applyInMessageOrder = null)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            throw new ZwaveJsProtocolException("WebSocket not connected", ZWaveErrorCodes());
        }

        var messageId = Interlocked.Increment(ref _messageCounter).ToString(CultureInfo.InvariantCulture);
        var pending = new PendingAnswer(applyInMessageOrder);
        _pending[messageId] = pending;

        var envelope = new JsonObject
        {
            ["messageId"] = messageId,
            ["command"] = command
        };
        if (args is not null)
        {
            var argsNode = JsonSerializer.SerializeToNode(args, args.GetType(), ZwaveJsJson.Default);
            if (argsNode is JsonObject argsObj)
            {
                foreach (var (key, value) in argsObj)
                {
                    envelope[key] = value?.DeepClone();
                }
            }
        }

        var payload = Encoding.UTF8.GetBytes(envelope.ToJsonString(ZwaveJsProtocol.JsonOptions));

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }

        _metrics.CommandsSent.Add(1);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            return await pending.Completion.Task.WaitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ZwaveJsProtocolException(
                $"zwave-js did not answer within {timeout.TotalSeconds:0} s.", Contracts.ZwaveErrorCodes.CommandTimedOut);
        }
        finally
        {
            _pending.TryRemove(messageId, out _);
        }
    }

    private static string ZWaveErrorCodes() => "websocket_not_connected";

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new ArraySegment<byte>(new byte[8192]);
        var ms = new MemoryStream();

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await OnDisconnectedAsync(socket, ct, "remote_closed");
                        return;
                    }
                    ms.Write(buffer.Array!, buffer.Offset, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                await DispatchAsync(text);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested || !ReferenceEquals(_socket, socket)) return;
            _logger.LogWarning(ex, "WebSocket receive loop terminated unexpectedly");
            await OnDisconnectedAsync(socket, ct, ex.Message);
        }
    }

    private async Task DispatchAsync(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse zwave-js-server payload");
            return;
        }

        if (node is not JsonObject obj) return;

        var type = obj["type"]?.GetValue<string>();
        if (type is null) return;

        if (type == ZwaveJsProtocol.ResultType)
        {
            var messageId = obj["messageId"]?.GetValue<string>() ?? string.Empty;
            var success = obj["success"]?.GetValue<bool>() ?? false;
            var resultNode = obj["result"];
            var errorCode = obj["errorCode"]?.GetValue<string>();
            var message = (obj["message"] ?? obj["zwaveErrorMessage"])?.GetValue<string>();
            if (_pending.TryGetValue(messageId, out var pending))
            {
                await AnswerAsync(pending, new ZwaveJsResultEnvelope(messageId, success, resultNode, errorCode, message));
            }
            return;
        }

        if (type == ZwaveJsProtocol.EventType)
        {
            await DispatchEventAsync(obj);
        }
    }

    private static async Task AnswerAsync(PendingAnswer pending, ZwaveJsResultEnvelope answer)
    {
        try
        {
            if (pending.ApplyInMessageOrder is not null) await pending.ApplyInMessageOrder(answer);
            pending.Completion.TrySetResult(answer);
        }
        catch (Exception ex)
        {
            pending.Completion.TrySetException(ex);
        }
    }

    internal Task DispatchMessageForTestAsync(string json) => DispatchAsync(json);

    private async Task DispatchEventAsync(JsonObject obj)
    {
        var eventObj = obj["event"] as JsonObject;
        if (eventObj is null) return;

        var eventName = eventObj["event"]?.GetValue<string>();
        switch (eventName)
        {
            case "value updated":
            case "value added":
            case "node value updated":
                await RaiseNodeValueUpdatedAsync(eventObj);
                break;
            case "value notification":
                await RaiseNodeValueUpdatedAsync(eventObj, isMomentary: true);
                break;
            case "notification":
                await RaiseLowBatteryAsync(eventObj);
                break;
            case "metadata updated":
                await RaiseNodeValueUnitAsync(eventObj);
                break;
            case "dead":
            case "alive":
                if (eventObj["nodeId"]?.GetValue<int>() is int changedNodeId && NodeReachabilityChanged is not null)
                {
                    await NodeReachabilityChanged.Invoke(changedNodeId, eventName == "alive");
                }
                break;
            case "node added":
                await RaiseNodeAddedAsync(eventObj);
                break;
            case "ready":
                await RaiseNodeReadyAsync(eventObj);
                break;
            case "grant security classes":
                var requested = eventObj["requested"] as JsonObject;
                await RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent(eventName,
                    RequestedSecurityClasses: ReadIntList(requested?["securityClasses"]),
                    ClientSideAuth: ReadBool(requested?["clientSideAuth"])));
                break;
            case "validate dsk and enter pin":
                await RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent(eventName, Dsk: eventObj["dsk"]?.GetValue<string>()));
                break;
            case "inclusion aborted":
            case "inclusion failed":
                await RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent(eventName));
                break;
            case "node removed":
                if ((eventObj["node"] as JsonObject)?["nodeId"]?.GetValue<int>() is int nodeId && NodeRemoved is not null)
                {
                    await NodeRemoved.Invoke(nodeId);
                }
                break;
            case "interview completed":
                if (eventObj["nodeId"]?.GetValue<int>() is int completedNodeId && NodeInterviewCompleted is not null)
                {
                    await NodeInterviewCompleted.Invoke(completedNodeId);
                }
                break;
            case "interview failed":
                if (eventObj["nodeId"]?.GetValue<int>() is int failedNodeId && NodeInterviewFailed is not null)
                {
                    var isFinal = (eventObj["args"] as JsonObject)?["isFinal"] is JsonValue final
                        && final.TryGetValue<bool>(out var finalValue) && finalValue;
                    await NodeInterviewFailed.Invoke(failedNodeId, isFinal);
                }
                break;
        }
    }

    private async Task RaiseNodeValueUpdatedAsync(JsonObject eventObj, bool isMomentary = false)
    {
        if (NodeValueUpdated is null) return;

        var nodeId = eventObj["nodeId"]?.GetValue<int>() ?? -1;
        var args = eventObj["args"] as JsonObject;
        if (args is null || nodeId < 0) return;

        var descriptor = new NodeValueDescriptor(
            CommandClass: args["commandClass"]?.GetValue<int>() ?? 0,
            CommandClassName: args["commandClassName"]?.GetValue<string>() ?? "Unknown",
            Property: ReadLooseString(args["property"]) ?? string.Empty,
            PropertyKey: ReadLooseString(args["propertyKey"]),
            Endpoint: args["endpoint"]?.GetValue<int>(),
            NewValue: UnboxJsonValue(isMomentary ? args["value"] : args["newValue"]),
            PrevValue: UnboxJsonValue(args["prevValue"]),
            PropertyKeyName: args["propertyKeyName"]?.GetValue<string>());

        await NodeValueUpdated.Invoke(new NodeValueUpdatedEvent(nodeId, descriptor, isMomentary));
    }

    private async Task RaiseLowBatteryAsync(JsonObject eventObj)
    {
        if (NodeValueUpdated is null || eventObj["nodeId"]?.GetValue<int>() is not int nodeId) return;
        if (eventObj["ccId"]?.GetValue<int>() != BatteryCommandClass || ReadLooseString((eventObj["args"] as JsonObject)?["eventType"]) != "battery low") return;

        await NodeValueUpdated.Invoke(new NodeValueUpdatedEvent(nodeId, new NodeValueDescriptor(
            BatteryCommandClass, "Battery", "isLow", PropertyKey: null, eventObj["endpointIndex"]?.GetValue<int>(), NewValue: true, PrevValue: null)));
    }

    private const int BatteryCommandClass = 0x80;

    private async Task RaiseNodeValueUnitAsync(JsonObject eventObj)
    {
        if (NodeValueUnitReported is null || eventObj["nodeId"]?.GetValue<int>() is not int nodeId) return;
        if (eventObj["args"] is not JsonObject args || args["metadata"] is not JsonObject metadata) return;

        await NodeValueUnitReported.Invoke(new NodeValueUnitEvent(
            nodeId,
            CommandClass: args["commandClass"]?.GetValue<int>() ?? 0,
            Property: ReadLooseString(args["property"]) ?? string.Empty,
            PropertyKey: ReadLooseString(args["propertyKey"]),
            Endpoint: args["endpoint"]?.GetValue<int>(),
            Unit: metadata["unit"]?.GetValue<string>()));
    }

    private async Task RaiseNodeAddedAsync(JsonObject eventObj)
    {
        var nodeObj = eventObj["node"] as JsonObject ?? eventObj;
        var info = ParseNodeInfo(nodeObj, fallbackNodeId: eventObj["nodeId"]?.GetValue<int>());
        if (info is null) return;

        if (NodeAdded is not null)
        {
            await NodeAdded.Invoke(new NodeAddedEvent(info.NodeId, info));
        }
        await RaiseInclusionProgressAsync(new ZwaveJsInclusionEvent("node added",
            NodeId: info.NodeId, LowSecurity: ReadBool((eventObj["result"] as JsonObject)?["lowSecurity"])));
    }

    private Task RaiseInclusionProgressAsync(ZwaveJsInclusionEvent evt) =>
        InclusionProgress?.Invoke(evt) ?? Task.CompletedTask;

    private static bool? ReadBool(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    private static List<int>? ReadIntList(JsonNode? node) =>
        node is JsonArray array
            ? array.OfType<JsonValue>().Select(v => v.TryGetValue<int>(out var i) ? (int?)i : null).OfType<int>().ToList()
            : null;

    private async Task RaiseNodeReadyAsync(JsonObject eventObj)
    {
        if (NodeAdded is null || eventObj["nodeState"] is not JsonObject nodeState) return;

        var info = ParseNodeInfo(nodeState, fallbackNodeId: eventObj["nodeId"]?.GetValue<int>());
        if (info is null) return;

        await NodeAdded.Invoke(new NodeAddedEvent(info.NodeId, info, IsInclusion: false));
    }

    private static NodeInfo? ParseNodeInfo(JsonObject nodeObj, int? fallbackNodeId = null)
    {
        var nodeId = nodeObj["nodeId"]?.GetValue<int>() ?? fallbackNodeId ?? -1;
        if (nodeId < 0 || ReadBool(nodeObj["isControllerNode"]) == true) return null;

        var endpointLabels = new Dictionary<int, string>();
        if (nodeObj["endpoints"] is JsonArray endpointsArray)
        {
            foreach (var endpoint in endpointsArray)
            {
                if (endpoint is JsonObject eo && eo["index"] is JsonValue index && index.TryGetValue<int>(out var endpointIndex)
                    && eo["endpointLabel"] is JsonValue label && label.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                {
                    endpointLabels[endpointIndex] = text;
                }
            }
        }

        var values = new List<NodeValueInfo>();
        if (nodeObj["values"] is JsonArray valuesArray)
        {
            foreach (var v in valuesArray)
            {
                if (v is JsonObject vo)
                {
                    var metadata = vo["metadata"] as JsonObject;
                    if (IsSecretValue(vo, metadata)) continue;
                    values.Add(new NodeValueInfo(
                        CommandClass: vo["commandClass"]?.GetValue<int>() ?? 0,
                        CommandClassName: vo["commandClassName"]?.GetValue<string>() ?? "Unknown",
                        Property: ReadLooseString(vo["property"]) ?? string.Empty,
                        PropertyKey: ReadLooseString(vo["propertyKey"]),
                        Endpoint: vo["endpoint"]?.GetValue<int>(),
                        Label: metadata?["label"]?.GetValue<string>() ?? vo["label"]?.GetValue<string>(),
                        Unit: metadata?["unit"]?.GetValue<string>() ?? vo["unit"]?.GetValue<string>(),
                        Writeable: metadata?["writeable"]?.GetValue<bool>() ?? vo["writeable"]?.GetValue<bool>() ?? false,
                        Value: UnboxJsonValue(vo["value"]),
                        PropertyKeyName: vo["propertyKeyName"]?.GetValue<string>(),
                        EndpointLabel: vo["endpoint"]?.GetValue<int>() is int valueEndpoint
                            && endpointLabels.TryGetValue(valueEndpoint, out var endpointLabel) ? endpointLabel : null));
                }
            }
        }

        return new NodeInfo(
            NodeId: nodeId,
            Manufacturer: (nodeObj["deviceConfig"] as JsonObject)?["manufacturer"]?.GetValue<string>(),
            Label: nodeObj["label"]?.GetValue<string>(),
            ProductId: ReadHexId(nodeObj["productId"]),
            ProductType: ReadHexId(nodeObj["productType"]),
            DeviceClass: ((nodeObj["deviceClass"] as JsonObject)?["generic"] as JsonObject)?["label"]?.GetValue<string>(),
            Values: values,
            IsDead: nodeObj["status"] is JsonValue status && status.TryGetValue<int>(out var statusCode) && statusCode == DeadNodeStatus,
            AwaitsContact: ReadBool(nodeObj["ready"]) == false && ReadLooseString(nodeObj["interviewStage"]) == CompletedInterviewStage);
    }

    private static bool IsSecretValue(JsonObject value, JsonObject? metadata) =>
        (value["commandClass"] is JsonValue commandClass && commandClass.TryGetValue<int>(out var id)
            && Contracts.ZWaveSecretCommandClasses.Ids.Contains(id))
        || (metadata?["secret"] is JsonValue secret && secret.TryGetValue<bool>(out var isSecret) && isSecret);

    private const int DeadNodeStatus = 3;

    private const string CompletedInterviewStage = "Complete";

    private static string? ReadHexId(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<int>(out var id)
            ? "0x" + id.ToString("x4", CultureInfo.InvariantCulture)
            : null;

    private async Task OnDisconnectedAsync(ClientWebSocket socket, CancellationToken ct, string reason)
    {
        socket.Abort();
        if (ct.IsCancellationRequested || !ReferenceEquals(_socket, socket)) return;

        if (Disconnected is not null)
        {
            try { await Disconnected.Invoke(reason); } catch { }
        }
        FailPending(reason);
    }

    internal const string DisconnectedErrorCode = "websocket_disconnected";

    private void FailPending(string reason)
    {
        foreach (var pending in _pending.Values)
        {
            pending.Completion.TrySetException(new ZwaveJsProtocolException($"WebSocket disconnected: {reason}", DisconnectedErrorCode));
        }
        _pending.Clear();
    }

    private static object? UnboxJsonValue(JsonNode? node)
    {
        if (node is null) return null;
        return node switch
        {
            JsonValue v when v.TryGetValue<bool>(out var b) => b,
            JsonValue v when v.TryGetValue<int>(out var i) => i,
            JsonValue v when v.TryGetValue<long>(out var l) => l,
            JsonValue v when v.TryGetValue<double>(out var d) => d,
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => node.ToJsonString()
        };
    }

    private static string? ReadLooseString(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<string>(out var s)) return s;
        if (v.TryGetValue<long>(out var l)) return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (v.TryGetValue<double>(out var d)) return d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync(CancellationToken.None);
        _sendLock.Dispose();
    }
}
