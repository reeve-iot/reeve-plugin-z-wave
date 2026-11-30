using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave;
using Reeve.Adapters.ZWave.Contracts;
using Xunit;

namespace Reeve.Adapters.ZWave.IntegrationTests;

public sealed class StubZwaveJsServerTests
{
    private const string AdapterInstanceId = "test-adapter";
    private static readonly TimeSpan PropagationBudget = TimeSpan.FromSeconds(5);

    private static (SessionBridge bridge, ZwaveJsServerSupervisor supervisor, ZwaveJsWebSocketClient ws,
                    InMemorySessionGateway gateway)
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
        var gateway = new InMemorySessionGateway();
        var bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance, Options.Create(opts), ws, supervisor, metrics, transportFactory: gateway);

        return (bridge, supervisor, ws, gateway);
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout, int pollMs = 25)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition()) return;
            await Task.Delay(pollMs);
        }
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
            await gateway.WaitForSnapshotAsync(TimeSpan.FromSeconds(15));

            await stub.FireNodeAddedAsync(
                nodeId: 12, label: "Aeotec Dimmer", manufacturer: "Aeotec",
                values: new[] { ("Multilevel Switch", 38, "currentValue", "%", (object?)0, false) });

            await WaitForAsync(() => gateway.Discovered().Any(d => d.ExternalId == $"{AdapterInstanceId}:12"), PropagationBudget);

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
            await gateway.WaitForSnapshotAsync(TimeSpan.FromSeconds(15));

            await WaitForAsync(() => bridge.BuildSnapshotAsync(cts.Token).GetAwaiter().GetResult().Devices.Count >= 3, PropagationBudget);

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
            await gateway.WaitForSnapshotAsync(TimeSpan.FromSeconds(15));

            await stub.FireNodeValueUpdatedAsync(
                nodeId: 2, commandClassName: "Multilevel Switch", commandClass: 38, property: "currentValue", newValue: 75);

            await WaitForAsync(() => gateway.States().Any(s => s.ExternalId == $"{AdapterInstanceId}:2"), PropagationBudget);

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
            await gateway.WaitForSnapshotAsync(TimeSpan.FromSeconds(15));

            var correlationId = Guid.NewGuid();
            var payload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(
                AdapterInstanceId, correlationId, NodeId: 2, CommandClassName: "Switch Multilevel",
                CommandClass: 38, Endpoint: null, Property: "targetValue", PropertyKey: null, Value: 50));

            var response = await gateway.SendCommandAsync(
                new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, payload), PropagationBudget);

            response.Success.Should().BeTrue();
            response.CorrelationId.Should().Be(correlationId);

            await WaitForAsync(() => stub.ReceivedSetValues.Any(c => c.NodeId == 2 && c.Property == "targetValue"), PropagationBudget);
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

    private sealed class InMemorySessionGateway : IWorkloadClientTransportFactory, IWorkloadClientTransport
    {
        private readonly ConcurrentQueue<SessionEnvelope> _received = new();
        private readonly Channel<byte[]> _toClient = Channel.CreateUnbounded<byte[]>();

        public IWorkloadClientTransport Create() => this;

        private IReadOnlyList<SessionEnvelope> Data =>
            _received.ToArray().Where(e => e.Type == SessionFrameType.Data).ToList();

        public IReadOnlyList<DeviceStateMessage> States() =>
            Data.Where(e => Kind(e) == "state").Select(e => SessionProtocol.TryReadPayload<DeviceStateMessage>(e).Payload!)
                .Where(p => p is not null).ToList();

        public IReadOnlyList<DiscoveredDeviceMessage> Discovered() =>
            Data.Where(e => Kind(e) == "discovered").Select(e => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(e).Payload!)
                .Where(p => p is not null).ToList();

        public async Task WaitForSnapshotAsync(TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (!_received.ToArray().Any(e => e.Type == SessionFrameType.Snapshot))
            {
                if (sw.Elapsed > timeout) throw new TimeoutException("No snapshot within the timeout.");
                await Task.Delay(20);
            }
        }

        public async Task<AdapterCommandResponse> SendCommandAsync(AdapterCommand command, TimeSpan timeout)
        {
            _toClient.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateCommand(command)));
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var resp = _received.ToArray()
                    .Where(e => e.Type == SessionFrameType.CommandResponse)
                    .Select(e => SessionProtocol.TryReadPayload<AdapterCommandResponse>(e).Payload)
                    .FirstOrDefault(r => r is not null && r.CorrelationId == command.CorrelationId);
                if (resp is not null) return resp;
                if (sw.Elapsed > timeout) throw new TimeoutException("No command response within the timeout.");
                await Task.Delay(20);
            }
        }

        private static string Kind(SessionEnvelope e)
        {
            if (e.Payload is not { } p || p.ValueKind != JsonValueKind.Object) return "unknown";
            if (p.TryGetProperty("adapterType", out _) && p.TryGetProperty("status", out _)) return "health";
            if (p.TryGetProperty("telemetry", out var t) && t.ValueKind == JsonValueKind.Object) return "state";
            if (p.TryGetProperty("vendor", out _)) return "discovered";
            return "unknown";
        }

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            var parsed = SessionProtocol.Parse(utf8Frame.Span);
            if (parsed is { IsSuccess: true, Envelope: { } env })
            {
                if (env.Type == SessionFrameType.Hello)
                {
                    _toClient.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(SessionProtocol.CreateHelloAck(
                        new HelloAckFrame(new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version), 30))));
                }
                else if (env.Type is not SessionFrameType.Heartbeat and not SessionFrameType.Ack)
                {
                    _received.Enqueue(env);
                }
            }

            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try { return await _toClient.Reader.ReadAsync(cancellationToken); }
            catch (OperationCanceledException) { return null; }
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
