using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Reeve.Adapters.ZWave.IntegrationTests;

public sealed class StubZwaveJsServer : IAsyncDisposable
{
    public sealed record SetValueCall(int NodeId, int CommandClass, string Property, int? Endpoint, string? PropertyKey, JsonNode? Value);
    public sealed record BeginInclusionCall(int Strategy);

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<bool> _firstClientConnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentBag<WebSocket> _liveSockets = new();
    private Task? _acceptLoop;

    public int Port { get; }
    public Uri Endpoint { get; }

    public ConcurrentQueue<SetValueCall> ReceivedSetValues { get; } = new();
    public ConcurrentQueue<BeginInclusionCall> ReceivedBeginInclusions { get; } = new();
    public ConcurrentQueue<string> ReceivedCommands { get; } = new();

    public bool SimulateServerDown { get; set; }

    public bool AnswersStartListening { get; init; } = true;

    public StubZwaveJsServer()
    {
        Port = GetFreePort();
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        Endpoint = new Uri($"ws://127.0.0.1:{Port}");
    }

    public Task Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(AcceptLoopAsync);
        return Task.CompletedTask;
    }

    public Task WaitForFirstClientAsync(TimeSpan timeout) =>
        _firstClientConnected.Task.WaitAsync(timeout);

    public async Task FireNodeValueUpdatedAsync(int nodeId, string commandClassName, int commandClass,
        string property, object? newValue, int? endpoint = null, string? propertyKey = null)
    {
        var evt = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject
            {
                ["source"] = "node",
                ["event"] = "value updated",
                ["nodeId"] = nodeId,
                ["args"] = new JsonObject
                {
                    ["commandClass"] = commandClass,
                    ["commandClassName"] = commandClassName,
                    ["property"] = property,
                    ["propertyKey"] = propertyKey,
                    ["endpoint"] = endpoint,
                    ["newValue"] = JsonValue.Create(newValue),
                    ["prevValue"] = null
                }
            }
        };
        await BroadcastAsync(evt.ToJsonString());
    }

    public async Task FireNodeAddedAsync(int nodeId, string label, string manufacturer,
        IEnumerable<(string CommandClassName, int CommandClass, string Property, string Unit, object? Value, bool Writeable)> values)
    {
        var valuesArr = new JsonArray();
        foreach (var v in values)
        {
            valuesArr.Add(new JsonObject
            {
                ["commandClass"] = v.CommandClass,
                ["commandClassName"] = v.CommandClassName,
                ["property"] = v.Property,
                ["metadata"] = new JsonObject { ["unit"] = v.Unit, ["writeable"] = v.Writeable },
                ["value"] = JsonValue.Create(v.Value)
            });
        }

        var evt = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject
            {
                ["source"] = "controller",
                ["event"] = "node added",
                ["nodeId"] = nodeId,
                ["node"] = new JsonObject
                {
                    ["nodeId"] = nodeId,
                    ["deviceConfig"] = new JsonObject { ["manufacturer"] = manufacturer },
                    ["label"] = label,
                    ["values"] = valuesArr
                }
            }
        };
        await BroadcastAsync(evt.ToJsonString());
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                if (!ctx.Request.IsWebSocketRequest)
                {
                    ctx.Response.StatusCode = 400;
                    ctx.Response.Close();
                    continue;
                }

                var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null);
                _liveSockets.Add(wsCtx.WebSocket);
                _firstClientConnected.TrySetResult(true);
                _ = Task.Run(() => HandleClientAsync(wsCtx.WebSocket, _cts.Token));
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task HandleClientAsync(WebSocket socket, CancellationToken ct)
    {
        var hello = new JsonObject
        {
            ["type"] = "version",
            ["driverVersion"] = "stub",
            ["serverVersion"] = "3.8.0-stub",
            ["homeId"] = 0xDEADBEEFu,
            ["minSchemaVersion"] = 1,
            ["maxSchemaVersion"] = 35
        };
        await SendAsync(socket, hello.ToJsonString());

        var buffer = new byte[8192];
        var ms = new MemoryStream();
        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                if (SimulateServerDown) continue;
                await HandleMessageAsync(socket, text);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
    }

    private async Task HandleMessageAsync(WebSocket socket, string json)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(json); }
        catch (JsonException) { return; }

        if (node is not JsonObject obj) return;

        var messageId = obj["messageId"]?.GetValue<string>();
        var command = obj["command"]?.GetValue<string>();
        if (messageId is null || command is null) return;

        ReceivedCommands.Enqueue(command);

        JsonObject result;
        switch (command)
        {
            case "set_api_schema":
                result = SuccessResult(messageId, new JsonObject());
                break;

            case "start_listening" when !AnswersStartListening:
                return;

            case "start_listening":
                result = SuccessResult(messageId, new JsonObject
                {
                    ["state"] = BuildCannedInventory()
                });
                break;

            case "node.set_value":
                var setNodeId = obj["nodeId"]?.GetValue<int>() ?? -1;
                var valueId = obj["valueId"] as JsonObject ?? new JsonObject();
                ReceivedSetValues.Enqueue(new SetValueCall(
                    NodeId: setNodeId,
                    CommandClass: valueId["commandClass"]?.GetValue<int>() ?? 0,
                    Property: valueId["property"]?.GetValue<string>() ?? string.Empty,
                    Endpoint: valueId["endpoint"]?.GetValue<int>(),
                    PropertyKey: valueId["propertyKey"]?.ToString(),
                    Value: obj["value"]?.DeepClone()));
                result = SuccessResult(messageId, new JsonObject());
                break;

            case "controller.begin_inclusion":
                var opts = obj["options"] as JsonObject;
                ReceivedBeginInclusions.Enqueue(new BeginInclusionCall(
                    opts?["strategy"]?.GetValue<int>() ?? -1));
                result = SuccessResult(messageId, new JsonObject { ["success"] = true });
                break;

            case "controller.stop_inclusion":
                result = SuccessResult(messageId, new JsonObject());
                break;

            default:
                result = new JsonObject
                {
                    ["type"] = "result",
                    ["messageId"] = messageId,
                    ["success"] = false,
                    ["errorCode"] = "unknown_command",
                    ["message"] = $"Stub does not implement '{command}'"
                };
                break;
        }

        await SendAsync(socket, result.ToJsonString());
    }

    private static JsonObject SuccessResult(string messageId, JsonNode? result) => new()
    {
        ["type"] = "result",
        ["messageId"] = messageId,
        ["success"] = true,
        ["result"] = result
    };

    private static JsonNode BuildCannedInventory() => new JsonObject
    {
        ["nodes"] = new JsonArray(
            new JsonObject
            {
                ["nodeId"] = 2,
                ["deviceConfig"] = new JsonObject { ["manufacturer"] = "Fibaro" },
                ["label"] = "Dimmer 2",
                ["values"] = new JsonArray(
                    new JsonObject
                    {
                        ["commandClass"] = 38,
                        ["commandClassName"] = "Multilevel Switch",
                        ["property"] = "currentValue",
                        ["unit"] = "%",
                        ["writeable"] = false,
                        ["value"] = 0
                    })
            },
            new JsonObject
            {
                ["nodeId"] = 5,
                ["deviceConfig"] = new JsonObject { ["manufacturer"] = "Aeotec" },
                ["label"] = "MultiSensor",
                ["values"] = new JsonArray(
                    new JsonObject
                    {
                        ["commandClass"] = 49,
                        ["commandClassName"] = "Sensor Multilevel",
                        ["property"] = "Air temperature",
                        ["unit"] = "C",
                        ["writeable"] = false,
                        ["value"] = 21
                    })
            },
            new JsonObject
            {
                ["nodeId"] = 9,
                ["deviceConfig"] = new JsonObject { ["manufacturer"] = "Yale" },
                ["label"] = "Smart Lock",
                ["values"] = new JsonArray(
                    new JsonObject
                    {
                        ["commandClass"] = 98,
                        ["commandClassName"] = "Door Lock",
                        ["property"] = "targetMode",
                        ["writeable"] = true,
                        ["value"] = "locked"
                    })
            })
    };

    private async Task BroadcastAsync(string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        foreach (var ws in _liveSockets)
        {
            if (ws.State != WebSocketState.Open) continue;
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch (WebSocketException) { }
            catch (ObjectDisposedException) { }
        }
    }

    private static async Task SendAsync(WebSocket socket, string payload)
    {
        var bytes = Encoding.UTF8.GetBytes(payload);
        try
        {
            await socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        try { _cts.Cancel(); } catch { }
        foreach (var ws in _liveSockets)
        {
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "shutdown", CancellationToken.None);
            }
            catch { }
        }
        try { _listener.Stop(); } catch { }
        try { _listener.Close(); } catch { }
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
            catch (OperationCanceledException) { }
        }
        _cts.Dispose();
    }
}
