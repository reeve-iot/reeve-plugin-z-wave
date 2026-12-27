using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;

namespace Reeve.Adapters.ZWave.TestSupport;

internal sealed class SessionTestGateway : IWorkloadClientTransportFactory
{
    private readonly InMemoryTransport _transport;

    public SessionTestGateway(int heartbeatSeconds = 30) => _transport = new InMemoryTransport(heartbeatSeconds, Changed.Raise);

    public ChangeSignal Changed { get; } = new();

    public IWorkloadClientTransport Create() => _transport;

    public IReadOnlyList<SessionEnvelope> Received => _transport.Received;

    public IReadOnlyList<SessionEnvelope> DataFrames =>
        _transport.Received.Where(e => e.Type == SessionFrameType.Data).ToList();

    public IReadOnlyList<SessionEnvelope> Snapshots =>
        _transport.Received.Where(e => e.Type == SessionFrameType.Snapshot).ToList();

    public IReadOnlyList<SessionEnvelope> CommandResponses =>
        _transport.Received.Where(e => e.Type == SessionFrameType.CommandResponse).ToList();

    public IReadOnlyList<DeviceStateMessage> States() => [.. StateFrames().Where(IsValue)];

    public IReadOnlyList<DeviceStateMessage> Statuses() => [.. StateFrames().Where(state => !IsValue(state))];

    public static bool IsValue(DeviceStateMessage state) => state.Telemetry.ContainsKey("commandClass");

    private IReadOnlyList<DeviceStateMessage> StateFrames() =>
        DataFrames.Where(e => KindOf(e) == "state")
            .Select(e => SessionProtocol.TryReadPayload<DeviceStateMessage>(e).Payload)
            .Where(p => p is not null).Select(p => p!).ToList();

    public IReadOnlyList<DiscoveredDeviceMessage> Discovered() =>
        DataFrames.Where(e => KindOf(e) == "discovered")
            .Select(e => SessionProtocol.TryReadPayload<DiscoveredDeviceMessage>(e).Payload)
            .Where(p => p is not null).Select(p => p!).ToList();

    public IReadOnlyList<AdapterHealthMessage> Healths() =>
        DataFrames.Where(e => KindOf(e) == "health")
            .Select(e => SessionProtocol.TryReadPayload<AdapterHealthMessage>(e).Payload)
            .Where(p => p is not null).Select(p => p!).ToList();

    internal static string KindOf(SessionEnvelope envelope)
    {
        if (envelope.Payload is not { } payload || payload.ValueKind != JsonValueKind.Object) return "unknown";
        if (payload.TryGetProperty("adapterType", out _) && payload.TryGetProperty("status", out _)) return "health";
        if (payload.TryGetProperty("telemetry", out var t) && t.ValueKind == JsonValueKind.Object) return "state";
        if (payload.TryGetProperty("vendor", out _)) return "discovered";
        return "unknown";
    }

    public Task WaitForSnapshotAsync(int index = 1, CancellationToken ct = default) =>
        WaitUntilAsync(() => Snapshots.Count >= index, ct);

    public async Task<AdapterCommandResponse> SendCommandAsync(AdapterCommand command, CancellationToken ct = default)
    {
        _transport.InjectToClient(SessionProtocol.CreateCommand(command));
        await WaitUntilAsync(() => CommandResponses
            .Select(e => SessionProtocol.TryReadPayload<AdapterCommandResponse>(e).Payload)
            .Any(r => r is not null && r.CorrelationId == command.CorrelationId), ct);

        return CommandResponses
            .Select(e => SessionProtocol.TryReadPayload<AdapterCommandResponse>(e).Payload!)
            .First(r => r.CorrelationId == command.CorrelationId);
    }

    public Task WaitUntilAsync(Func<bool> condition, CancellationToken ct = default) =>
        Changed.UntilAsync(condition, "the expected session traffic", cancellationToken: ct);

    private sealed class InMemoryTransport : IWorkloadClientTransport
    {
        private readonly int _heartbeatSeconds;
        private readonly Action _changed;
        private readonly ConcurrentQueue<SessionEnvelope> _received = new();
        private readonly Channel<byte[]> _toClient = Channel.CreateUnbounded<byte[]>();

        public InMemoryTransport(int heartbeatSeconds, Action changed)
        {
            _heartbeatSeconds = heartbeatSeconds;
            _changed = changed;
        }

        public IReadOnlyList<SessionEnvelope> Received => _received.ToArray();

        public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task SendAsync(ReadOnlyMemory<byte> utf8Frame, CancellationToken cancellationToken)
        {
            var parsed = SessionProtocol.Parse(utf8Frame.Span);
            if (parsed is { IsSuccess: true, Envelope: { } env })
            {
                if (env.Type == SessionFrameType.Hello)
                {
                    InjectToClient(SessionProtocol.CreateHelloAck(
                        new HelloAckFrame(new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version), _heartbeatSeconds)));
                }
                else if (env.Type != SessionFrameType.Heartbeat && env.Type != SessionFrameType.Ack)
                {
                    _received.Enqueue(env);
                    _changed();
                }
            }

            return Task.CompletedTask;
        }

        public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await _toClient.Reader.ReadAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public Task CloseAsync(WebSocketCloseStatus status, string reason, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public void InjectToClient(SessionEnvelope envelope) =>
            _toClient.Writer.TryWrite(SessionProtocol.SerializeToUtf8Bytes(envelope));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal static class SnapshotValues
{
    public static IReadOnlyList<DeviceStateMessage> Values(this SnapshotPayload snapshot) => [.. snapshot.States.Where(SessionTestGateway.IsValue)];
}
