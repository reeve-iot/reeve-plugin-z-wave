using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.IntegrationTests;

public sealed class StubZwaveJsServerTests
{
    private const string AdapterInstanceId = "test-adapter";

    private static (SessionBridge bridge, ZwaveJsServerSupervisor supervisor, ZwaveJsWebSocketClient ws,
                    SessionTestGateway gateway)
        BuildAdapter(int stubPort, bool networkKeysConfigured)
    {
        var opts = new ZWaveAdapterOptions
        {
            AdapterInstanceId = AdapterInstanceId,
            ZwaveJsServerPort = stubPort,
            GatewayUrl = "ws://mock/ws/workloads/" + AdapterInstanceId,
            WorkloadToken = "rwt_test",
            SpecHash = "sha256:" + new string('a', 64),
            CacheDirectory = Path.Combine(Path.GetTempPath(), $"zwave-stub-{Guid.NewGuid():N}"),
            KeyHashStateFile = Path.Combine(Path.GetTempPath(), $"zwave-stub-{Guid.NewGuid():N}.key-hash")
        };

        if (networkKeysConfigured)
        {
            opts.NetworkKeyS0 = new string('a', 32);
            opts.NetworkKeyS2Unauthenticated = new string('b', 32);
            opts.NetworkKeyS2Authenticated = new string('c', 32);
            opts.NetworkKeyS2AccessControl = new string('d', 32);
        }

        var factory = new FakeZwaveJsServerProcessFactory(() => new FakeZwaveJsServerProcess());
        var probe = new FakeZwaveJsServerHealthProbe();
        var metrics = new ZWaveMetrics();

        var supervisor = new ZwaveJsServerSupervisor(
            Options.Create(opts), factory, probe, NullLogger<ZwaveJsServerSupervisor>.Instance, metrics);

        var ws = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, metrics);
        var gateway = new SessionTestGateway();
        var bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance, Options.Create(opts), ws, supervisor, metrics, transportFactory: gateway);

        return (bridge, supervisor, ws, gateway);
    }

    [Fact]
    public async Task A_node_that_becomes_ready_after_the_inventory_was_sent_keeps_its_values()
    {
        await using var stub = new StubZwaveJsServer { AnswersStartListening = false };
        await stub.Start();
        await using var client = new ZwaveJsWebSocketClient(NullLogger<ZwaveJsWebSocketClient>.Instance, new ZWaveMetrics());
        var applied = new List<(bool WhileReceiving, int Values)>();
        var receiving = new AsyncLocal<bool>();
        client.NodeAdded += added =>
        {
            applied.Add((receiving.Value, added.Node.Values!.Count));
            return Task.CompletedTask;
        };
        await client.ConnectAsync(new Uri($"ws://127.0.0.1:{stub.Port}"), CancellationToken.None);
        var listening = client.StartListeningAsync(CancellationToken.None);
        receiving.Value = true;

        await client.DispatchMessageForTestAsync(
            """{"type":"result","messageId":"1","success":true,"result":{"state":{"nodes":[{"nodeId":7,"ready":false,"values":[]}]}}}""");
        await client.DispatchMessageForTestAsync(
            """{"type":"event","event":{"source":"node","event":"ready","nodeId":7,"nodeState":{"nodeId":7,"values":[{"commandClass":37,"property":"currentValue","value":true}]}}}""");

        applied.Should().Equal([(true, 0), (true, 1)], "the inventory must be applied while its message is handled, before the next one is read");
        await listening;
    }

    [Fact]
    public async Task Node_added_event_publishes_session_discovery_frame()
    {
        await using var stub = new StubZwaveJsServer();
        await stub.Start();

        var (bridge, supervisor, ws, gateway) = BuildAdapter(stub.Port, networkKeysConfigured: false);
        await using var wsAlias = ws;

        var cts = new CancellationTokenSource();
        try
        {
            _ = ((Microsoft.Extensions.Hosting.IHostedService)bridge).StartAsync(cts.Token);
            await stub.WaitForFirstClientAsync(TimeSpan.FromSeconds(15));
            await gateway.WaitForSnapshotAsync();

            await stub.FireNodeAddedAsync(
                nodeId: 12, label: "Aeotec Dimmer", manufacturer: "Aeotec",
                values: new[] { ("Multilevel Switch", 38, "currentValue", "%", (object?)0, false) });

            await gateway.WaitUntilAsync(() => gateway.Discovered().Any(d => d.ExternalId == $"{AdapterInstanceId}:12"));

            gateway.Discovered().Should().Contain(d => d.ExternalId == $"{AdapterInstanceId}:12" && d.Vendor == "Aeotec",
                "node-added must surface as a DiscoveredDeviceMessage DATA frame on the session plane");
        }
        finally
        {
            await cts.CancelAsync();
            try { await ((Microsoft.Extensions.Hosting.IHostedService)bridge).StopAsync(CancellationToken.None); } catch { }
            await supervisor.DisposeAsync();
        }
    }

    [Fact]
    public async Task Snapshot_is_seeded_from_start_listening_existing_network_state()
    {
        await using var stub = new StubZwaveJsServer();
        await stub.Start();

        var (bridge, supervisor, ws, gateway) = BuildAdapter(stub.Port, networkKeysConfigured: false);
        await using var wsAlias = ws;

        var cts = new CancellationTokenSource();
        try
        {
            _ = ((Microsoft.Extensions.Hosting.IHostedService)bridge).StartAsync(cts.Token);
            await stub.WaitForFirstClientAsync(TimeSpan.FromSeconds(15));
            await gateway.WaitForSnapshotAsync();

            await gateway.WaitUntilAsync(() => gateway.Discovered().Count >= 3);

            var snapshot = await ((IWorkloadSessionOwner)bridge).BuildSnapshotAsync(cts.Token);
            snapshot.Devices.Select(d => d.ExternalId).Should().Contain(new[]
            {
                $"{AdapterInstanceId}:2", $"{AdapterInstanceId}:5", $"{AdapterInstanceId}:9"
            }, "start_listening seeds the snapshot with every node zwave-js already knows about");
        }
        finally
        {
            await cts.CancelAsync();
            try { await ((Microsoft.Extensions.Hosting.IHostedService)bridge).StopAsync(CancellationToken.None); } catch { }
            await supervisor.DisposeAsync();
        }
    }

    [Fact]
    public async Task Value_update_publishes_session_state_frame()
    {
        await using var stub = new StubZwaveJsServer();
        await stub.Start();

        var (bridge, supervisor, ws, gateway) = BuildAdapter(stub.Port, networkKeysConfigured: false);
        await using var wsAlias = ws;

        var cts = new CancellationTokenSource();
        try
        {
            _ = ((Microsoft.Extensions.Hosting.IHostedService)bridge).StartAsync(cts.Token);
            await stub.WaitForFirstClientAsync(TimeSpan.FromSeconds(15));
            await gateway.WaitForSnapshotAsync();

            await stub.FireNodeValueUpdatedAsync(
                nodeId: 2, commandClassName: "Multilevel Switch", commandClass: 38, property: "currentValue", newValue: 75);

            await gateway.WaitUntilAsync(() => gateway.States().Any(s => s.ExternalId == $"{AdapterInstanceId}:2"));

            var state = gateway.States().Last(s => s.ExternalId == $"{AdapterInstanceId}:2");
            state.Telemetry.Should().ContainKey("commandClass");
            state.Telemetry.Should().ContainKey("value");
        }
        finally
        {
            await cts.CancelAsync();
            try { await ((Microsoft.Extensions.Hosting.IHostedService)bridge).StopAsync(CancellationToken.None); } catch { }
            await supervisor.DisposeAsync();
        }
    }

    [Fact]
    public async Task Session_command_dispatches_zwave_set_value()
    {
        await using var stub = new StubZwaveJsServer();
        await stub.Start();

        var (bridge, supervisor, ws, gateway) = BuildAdapter(stub.Port, networkKeysConfigured: false);
        await using var wsAlias = ws;

        var cts = new CancellationTokenSource();
        try
        {
            _ = ((Microsoft.Extensions.Hosting.IHostedService)bridge).StartAsync(cts.Token);
            await stub.WaitForFirstClientAsync(TimeSpan.FromSeconds(15));
            await gateway.WaitForSnapshotAsync();

            var correlationId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(
                AdapterInstanceId, correlationId, NodeId: 2, CommandClassName: "Switch Multilevel",
                CommandClass: 38, Endpoint: null, Property: "targetValue", PropertyKey: null, Value: 50));

            var response = await gateway.SendCommandAsync(
                new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, payload));

            response.Success.Should().BeTrue();
            response.CorrelationId.Should().Be(correlationId);

            var setValue = stub.ReceivedSetValues.First(c => c.NodeId == 2 && c.Property == "targetValue");
            setValue.CommandClass.Should().Be(38);
            setValue.Value!.GetValue<int>().Should().Be(50);
        }
        finally
        {
            await cts.CancelAsync();
            try { await ((Microsoft.Extensions.Hosting.IHostedService)bridge).StopAsync(CancellationToken.None); } catch { }
            await supervisor.DisposeAsync();
        }
    }
}
