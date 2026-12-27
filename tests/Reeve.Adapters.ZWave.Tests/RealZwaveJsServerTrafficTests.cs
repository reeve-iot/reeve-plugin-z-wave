using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class RealZwaveJsServerTrafficTests
{
    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "zwave-js-server-3.12.0", name));

    private static ZwaveJsWebSocketClient NewClient() =>
        new(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());

    [Fact]
    public async Task A_start_listening_result_seeds_every_interviewed_node_with_its_identity()
    {
        var client = NewClient();
        var seeded = new List<NodeInfo>();
        client.NodeAdded += evt => { seeded.Add(evt.Node); return Task.CompletedTask; };
        var message = JsonNode.Parse(Fixture("start-listening-result.json"))!.AsObject();

        await client.SeedFromStartListeningAsync(new ZwaveJsResultEnvelope("2", true, message["result"], null, null));

        seeded.Select(n => n.NodeId).Should().Equal([5], "node 1 is the controller itself");
        var sensor = seeded.Single(n => n.NodeId == 5);
        sensor.Manufacturer.Should().Be("AEON Labs");
        sensor.Label.Should().Be("ZW100");
        sensor.ProductType.Should().Be("0x0002");
        sensor.ProductId.Should().Be("0x0064");
        sensor.DeviceClass.Should().Be("Multilevel Sensor");
        sensor.Values.Should().HaveCount(9);
        sensor.Values!.Single(v => v.CommandClass == 112).Property.Should().Be("3");
        sensor.Values!.Single(v => v.Property == "Air temperature").Unit.Should().Be("°C");
    }

    [Fact]
    public async Task A_node_added_event_is_raised_with_its_device_class()
    {
        var client = NewClient();
        NodeInfo? added = null;
        client.NodeAdded += evt => { added = evt.Node; return Task.CompletedTask; };

        await client.DispatchMessageForTestAsync(Fixture("node-added-event.json"));

        added.Should().NotBeNull();
        added!.NodeId.Should().Be(6);
        added.DeviceClass.Should().Be("Binary Switch");
        added.ProductId.Should().BeNull();
        added.Values.Should().BeEmpty();
    }

    [Fact]
    public async Task A_node_ready_event_redescribes_the_node_with_its_interviewed_values()
    {
        var client = NewClient();
        NodeInfo? ready = null;
        client.NodeAdded += evt => { ready = evt.Node; return Task.CompletedTask; };
        var sensor = JsonNode.Parse(Fixture("start-listening-result.json"))!["result"]!["state"]!["nodes"]!.AsArray()
            .Single(n => n!["nodeId"]!.GetValue<int>() == 5)!.DeepClone();
        var readyEvent = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject { ["source"] = "node", ["event"] = "ready", ["nodeId"] = 5, ["nodeState"] = sensor },
        };

        await client.DispatchMessageForTestAsync(readyEvent.ToJsonString());

        ready.Should().NotBeNull("zwave-js reports a finished interview of a new node with the ready event");
        ready!.NodeId.Should().Be(5);
        ready.DeviceClass.Should().Be("Multilevel Sensor");
        ready.Values.Should().HaveCount(9);
    }

    [Fact]
    public async Task A_failure_while_handling_an_event_tears_the_socket_down()
    {
        await using var server = await LoopbackZwaveJsServer.StartAsync();
        var client = NewClient();
        client.NodeAdded += _ => throw new InvalidOperationException("handler failed");
        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += reason => { disconnected.TrySetResult(reason); return Task.CompletedTask; };

        await client.ConnectAsync(server.Endpoint, CancellationToken.None);
        await server.SendAsync(Fixture("node-added-event.json"));
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        client.IsConnected.Should().BeFalse("a broken session must let the adapter loop reconnect and reseed");
        await client.DisposeAsync();
    }

    [Fact]
    public async Task Closing_the_session_neither_waits_on_a_silent_server_nor_reports_a_drop()
    {
        await using var server = await LoopbackZwaveJsServer.StartAsync();
        var client = NewClient();
        var drops = 0;
        client.Disconnected += _ => { Interlocked.Increment(ref drops); return Task.CompletedTask; };
        await client.ConnectAsync(server.Endpoint, CancellationToken.None);

        await client.DisconnectAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        client.IsConnected.Should().BeFalse();
        drops.Should().Be(0, "a disconnect the adapter makes itself is not a dropped session");
    }

    [Fact]
    public async Task A_node_removed_event_names_the_node_inside_its_dump()
    {
        var client = NewClient();
        int? removed = null;
        client.NodeRemoved += nodeId => { removed = nodeId; return Task.CompletedTask; };
        var node = JsonNode.Parse(Fixture("node-added-event.json"))!["event"]!["node"]!.DeepClone();
        var removal = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject { ["source"] = "controller", ["event"] = "node removed", ["node"] = node, ["reason"] = 0 },
        };

        await client.DispatchMessageForTestAsync(removal.ToJsonString());

        removed.Should().Be(6);
    }

    [Fact]
    public async Task A_value_added_after_the_node_is_ready_is_raised_as_a_value_with_its_current_value()
    {
        var client = NewClient();
        NodeValueUpdatedEvent? raised = null;
        client.NodeValueUpdated += evt => { raised = evt; return Task.CompletedTask; };
        var added = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject
            {
                ["source"] = "node",
                ["event"] = "value added",
                ["nodeId"] = 5,
                ["args"] = new JsonObject
                {
                    ["commandClassName"] = "Notification",
                    ["commandClass"] = 113,
                    ["endpoint"] = 0,
                    ["property"] = "Access Control",
                    ["propertyKey"] = "Door state",
                    ["newValue"] = 23,
                    ["propertyName"] = "Access Control",
                    ["propertyKeyName"] = "Door state",
                },
            },
        };

        await client.DispatchMessageForTestAsync(added.ToJsonString());

        raised.Should().NotBeNull("a value created after the interview must not wait for its next update");
        raised!.NodeId.Should().Be(5);
        raised.IsMomentary.Should().BeFalse();
        raised.Args.Property.Should().Be("Access Control");
        raised.Args.PropertyKey.Should().Be("Door state");
        raised.Args.NewValue.Should().Be(23);
    }

    [Fact]
    public async Task A_value_notification_is_raised_as_a_momentary_value_carrying_its_value()
    {
        var client = NewClient();
        NodeValueUpdatedEvent? raised = null;
        client.NodeValueUpdated += evt => { raised = evt; return Task.CompletedTask; };
        var notification = new JsonObject
        {
            ["type"] = "event",
            ["event"] = new JsonObject
            {
                ["source"] = "node",
                ["event"] = "value notification",
                ["nodeId"] = 9,
                ["args"] = new JsonObject
                {
                    ["commandClassName"] = "Central Scene",
                    ["commandClass"] = 91,
                    ["property"] = "scene",
                    ["propertyKey"] = "002",
                    ["endpoint"] = 0,
                    ["value"] = 3,
                    ["propertyName"] = "scene",
                    ["propertyKeyName"] = "002",
                },
            },
        };

        await client.DispatchMessageForTestAsync(notification.ToJsonString());

        raised.Should().NotBeNull("Central Scene button presses arrive only as value notifications");
        raised!.NodeId.Should().Be(9);
        raised.IsMomentary.Should().BeTrue();
        raised.Args.CommandClass.Should().Be(91);
        raised.Args.PropertyKey.Should().Be("002");
        raised.Args.NewValue.Should().Be(3);
    }

    private sealed class LoopbackZwaveJsServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly TaskCompletionSource<WebSocket> _socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Uri Endpoint { get; private init; } = null!;

        public static Task<LoopbackZwaveJsServer> StartAsync()
        {
            var listenerSocket = new TcpListener(IPAddress.Loopback, 0);
            listenerSocket.Start();
            var port = ((IPEndPoint)listenerSocket.LocalEndpoint).Port;
            listenerSocket.Stop();

            var server = new LoopbackZwaveJsServer { Endpoint = new Uri($"ws://127.0.0.1:{port}/") };
            server._listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            server._listener.Start();
            _ = server.AcceptAsync();
            return Task.FromResult(server);
        }

        private async Task AcceptAsync()
        {
            try
            {
                var context = await _listener.GetContextAsync();
                var ws = await context.AcceptWebSocketAsync(subProtocol: null);
                _socket.TrySetResult(ws.WebSocket);
                var buffer = new byte[4096];
                while (ws.WebSocket.State == WebSocketState.Open)
                {
                    var result = await ws.WebSocket.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close) break;
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or WebSocketException or ObjectDisposedException)
            {
                _socket.TrySetException(ex);
            }
        }

        public async Task SendAsync(string text)
        {
            var socket = await _socket.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        public ValueTask DisposeAsync()
        {
            _listener.Close();
            return ValueTask.CompletedTask;
        }
    }
}
