using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Adapters.Protocol.MockGateway;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.SessionTests;

public sealed class ZWaveSessionTests : IClassFixture<SessionScenario>
{
    private readonly SessionScenario _scenario;

    public ZWaveSessionTests(SessionScenario scenario) => _scenario = scenario;

    private GatewayFrameRecorder Recorder => _scenario.Recorder;

    private string Because => _scenario.Transcript();

    [Fact]
    public void EveryHello_IsWellFormedAndBindsTheAdaptersOwnIdentity()
    {
        Recorder.AcceptedHellos.Should().NotBeEmpty(
            "the gateway must have accepted at least one HELLO from the adapter.\n" + Because);

        for (var i = 0; i < Recorder.AcceptedHellos.Count; i++)
        {
            var hello = Recorder.AcceptedHellos[i];

            var verdict = HelloConformance.Verify(hello, _scenario.InstanceId);
            verdict.IsValid.Should().BeTrue(
                $"HELLO #{i} must satisfy HelloConformance; error was {verdict.Error}.\n" + Because);

            hello.SpecHash.Should().Be(SessionScenario.SpecHash,
                $"HELLO #{i} must echo REEVE_SPEC_HASH verbatim.\n" + Because);
            hello.AppVersion.Should().Be(SessionScenario.AppVersion,
                $"HELLO #{i} must echo the adapter appVersion.\n" + Because);
            hello.InstanceId.Should().Be(_scenario.InstanceId.ToString(),
                $"HELLO #{i} must claim the instance the gateway route is bound to.\n" + Because);

            hello.Protocol.Version.Should().Be(ProtocolConstants.Version,
                $"HELLO #{i} must advertise the protocol version the linked SDK implements.\n" + Because);
            hello.Protocol.MinSupported.Should().Be(ProtocolConstants.Version,
                $"HELLO #{i} must advertise an N-1 floor the gateway can negotiate against.\n" + Because);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Snapshot_PrecedesEveryDataFrameInEverySession(int sessionOrdinal)
    {
        Recorder.ConnectionCount.Should().BeGreaterThan(sessionOrdinal,
            $"the adapter must have established connection #{sessionOrdinal}.\n" + Because);

        var frames = Recorder.FramesForSession(sessionOrdinal);

        frames.Count(f => f.Type == SessionFrameType.Data).Should().BeGreaterThan(0,
            $"session #{sessionOrdinal} must carry incremental DATA for the ordering check to mean anything.\n" + Because);

        Recorder.SnapshotPrecededDataInSession(sessionOrdinal).Should().BeTrue(
            $"session #{sessionOrdinal} must open with a full-state SNAPSHOT before any incremental DATA.\n" + Because);

        var firstDataPlane = frames.FirstOrDefault(f =>
            f.Type is SessionFrameType.Snapshot or SessionFrameType.Data);
        firstDataPlane.Should().NotBeNull();
        firstDataPlane!.Type.Should().Be(SessionFrameType.Snapshot,
            $"the first data-plane frame of session #{sessionOrdinal} must be the SNAPSHOT.\n" + Because);
    }

    [Fact]
    public void Reconnect_RepeatsTheHandshakeAndRebuildsTheSnapshotFromLiveState()
    {
        Recorder.ConnectionCount.Should().BeGreaterThanOrEqualTo(2,
            "a forced disconnect must be answered by a real reconnect on a fresh socket.\n" + Because);
        Recorder.AcceptedHellos.Should().HaveCountGreaterThanOrEqualTo(2,
            "the reconnected session must present a fresh HELLO.\n" + Because);
        Recorder.ProtocolViolations.Should().BeEmpty(
            "the adapter must never re-send HELLO in-band on a live socket.\n" + Because);

        var snapshots = Recorder.Snapshots();
        snapshots.Should().HaveCountGreaterThanOrEqualTo(2,
            "every (re)connect must push its own SNAPSHOT.\n" + Because);
        Recorder.FramesForSession(1).Should().Contain(f => f.Type == SessionFrameType.Snapshot,
            "the SNAPSHOT for the reconnect must be sent on the RECONNECTED socket, not counted from the first one.\n" + Because);

        var first = snapshots[0];
        var afterReconnect = snapshots[1];

        first.Devices.Should().NotContain(d => d.ExternalId == _scenario.NodeAddedInSessionZeroExternalId,
            "node 3 did not exist yet when the first snapshot was built — if it appears, the scenario is not proving freshness.\n" + Because);

        afterReconnect.Devices.Should().Contain(d => d.ExternalId == _scenario.NodeAddedInSessionZeroExternalId,
            "the reconnect SNAPSHOT must be REBUILT from live state (BuildSnapshotAsync), so it must carry the node discovered during the previous session.\n" + Because);
        afterReconnect.States.Should().Contain(s => s.ExternalId == _scenario.NodeAddedInSessionZeroExternalId,
            "the reconnect SNAPSHOT must resynchronise the latest telemetry too, not just the device list.\n" + Because);
    }

    [Fact]
    public void Command_RoundTripsThroughTheOwnerCarryingTheSameCorrelationId()
    {
        _scenario.SetValueCorrelationId.Should().NotBe(_scenario.UnknownKindCorrelationId);

        _scenario.CommandResponses.Should().HaveCountGreaterThanOrEqualTo(2,
            "each inbound COMMAND must be answered with a COMMAND_RESPONSE frame.\n" + Because);

        var setValue = _scenario.CommandResponses[0];
        setValue.CorrelationId.Should().Be(_scenario.SetValueCorrelationId,
            "the response to the set_value COMMAND must carry that command's correlation id.\n" + Because);
        setValue.Success.Should().BeTrue(
            "the set_value COMMAND was handled by the adapter against a connected zwave-js link.\n" + Because);

        var unknown = _scenario.CommandResponses[1];
        unknown.CorrelationId.Should().Be(_scenario.UnknownKindCorrelationId,
            "the response to the unsupported COMMAND must carry that command's correlation id.\n" + Because);
        unknown.Success.Should().BeFalse(Because);
        unknown.ErrorCode.Should().Be("unknown_command", Because);
    }

    [Fact]
    public void EveryDataFrame_CarriesAWellKnownSessionDataKindMatchingItsPayload()
    {
        var data = Recorder.FramesOfType(SessionFrameType.Data);
        data.Should().NotBeEmpty("the adapter must have emitted incremental DATA.\n" + Because);

        foreach (var frame in data)
        {
            SessionDataKinds.IsWellKnown(frame.Envelope.DataKind).Should().BeTrue(
                $"DATA frame {frame.MessageId} carried dataKind '{frame.Envelope.DataKind}', which is not one of the well-known SessionDataKinds constants.\n" + Because);
        }

        var states = Payloads<DeviceStateMessage>(data, SessionDataKinds.State);
        states.Should().NotBeEmpty($"a zwave-js value update must be published as dataKind '{SessionDataKinds.State}'.\n" + Because);
        states.Should().OnlyContain(s => s.Telemetry != null && s.Telemetry.Count > 0,
            $"every '{SessionDataKinds.State}' frame must bind to a DeviceStateMessage with telemetry.\n" + Because);
        states.Should().Contain(s => s.ExternalId == _scenario.NodeAddedInSessionZeroExternalId, Because);

        var discovered = Payloads<DiscoveredDeviceMessage>(data, SessionDataKinds.Discovered);
        discovered.Should().NotBeEmpty($"a zwave-js node inclusion must be published as dataKind '{SessionDataKinds.Discovered}'.\n" + Because);
        discovered.Should().OnlyContain(d => !string.IsNullOrWhiteSpace(d.Vendor),
            $"every '{SessionDataKinds.Discovered}' frame must bind to a DiscoveredDeviceMessage.\n" + Because);

        var health = Payloads<AdapterHealthMessage>(data, SessionDataKinds.Health);
        health.Should().NotBeEmpty($"an adapter health transition must be published as dataKind '{SessionDataKinds.Health}'.\n" + Because);
        health.Should().OnlyContain(h => h.AdapterType == ZWaveAdapterType.Value,
            $"every '{SessionDataKinds.Health}' frame must bind to this adapter's AdapterHealthMessage.\n" + Because);
    }

    private static IReadOnlyList<T> Payloads<T>(IEnumerable<RecordedFrame> frames, string dataKind) =>
        frames.Where(f => f.Envelope.DataKind == dataKind)
              .Select(f => SessionProtocol.TryReadPayload<T>(f.Envelope).Payload)
              .Where(p => p is not null)
              .Select(p => p!)
              .ToList();
}

public sealed class SessionScenario : IAsyncLifetime
{
    internal const string SpecHash = "sha256:zwave-session-spec-hash";
    internal const string AppVersion = "0.0.0-session-test";

    private const int NodeInSessionZero = 3;
    private const int NodeInSessionOne = 9;
    private const int BinarySwitchCommandClass = 0x25;

    private static readonly TimeSpan PublishInterval = TimeSpan.FromMilliseconds(200);

    private readonly StubZwaveJsWebSocket _ws = new();
    private readonly StubHealthSource _health = new() { IsHealthy = true };
    private readonly ChangeSignal _changed = new();
    private readonly MockWorkloadGateway _gateway;

    private SessionBridge _bridge = null!;
    private ZwaveJsServerSupervisor _supervisor = null!;

    public SessionScenario()
    {
        var frames = new GatewayFrameSignal(_changed.Raise);
        _gateway = new MockWorkloadGateway(clock: frames.Timestamp);
        frames.Observe(_gateway.Recorder);
    }

    public Guid InstanceId { get; } = Guid.NewGuid();

    public GatewayFrameRecorder Recorder => _gateway.Recorder;

    public IReadOnlyList<AdapterCommandResponse> CommandResponses { get; private set; } = [];

    public Guid SetValueCorrelationId { get; } = Guid.NewGuid();

    public Guid UnknownKindCorrelationId { get; } = Guid.NewGuid();

    public string NodeAddedInSessionZeroExternalId => $"{InstanceId}:{NodeInSessionZero}";

    public async ValueTask InitializeAsync()
    {
        var options = Options.Create(new ZWaveAdapterOptions
        {
            AdapterInstanceId = InstanceId.ToString(),
            GatewayUrl = $"ws://mock-gateway.invalid/ws/workloads/{InstanceId}",
            WorkloadToken = "rwt_session_test",
            SpecHash = SpecHash,
            AppVersion = AppVersion,
            StatePublishInterval = PublishInterval,
        });

        var metrics = new ZWaveMetrics();

        _supervisor = new ZwaveJsServerSupervisor(
            options,
            new InertProcessFactory(),
            new AlwaysListeningProbe(),
            NullLogger<ZwaveJsServerSupervisor>.Instance,
            metrics);

        _bridge = new SessionBridge(
            NullLogger<SessionBridge>.Instance,
            options,
            _ws,
            _supervisor,
            metrics,
            transportFactory: _gateway,
            healthSource: _health);

        await _bridge.StartAsync(CancellationToken.None);

        await WaitAsync(() => Recorder.ConnectionCount >= 1 && Recorder.Snapshots().Count >= 1);

        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(NodeInSessionZero, BuildNode(NodeInSessionZero)));
        await _ws.RaiseValueUpdatedAsync(BuildValueUpdate(NodeInSessionZero, newValue: true));
        await WaitAsync(() =>
            HasData(0, SessionDataKinds.Discovered) && HasData(0, SessionDataKinds.State));

        _health.LastError = "induced-degradation";
        _health.IsHealthy = false;
        await WaitAsync(() => HasData(0, SessionDataKinds.Health));
        _health.IsHealthy = true;

        var setValuePayload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(
            AdapterInstanceId: InstanceId.ToString(),
            CorrelationId: SetValueCorrelationId,
            NodeId: NodeInSessionZero,
            CommandClassName: "Binary Switch",
            CommandClass: BinarySwitchCommandClass,
            Endpoint: 0,
            Property: "targetValue",
            PropertyKey: null,
            Value: true));

        await _gateway.SendCommandAsync(
            new AdapterCommand(SessionBridge.SetValueCommandKind, SetValueCorrelationId, setValuePayload));
        await WaitAsync(() => Recorder.CommandResponses().Count >= 1);

        await _gateway.SendCommandAsync(
            new AdapterCommand("zwave.not_a_real_command_kind", UnknownKindCorrelationId));
        await WaitAsync(() => Recorder.CommandResponses().Count >= 2);

        CommandResponses = Recorder.CommandResponses();

        var connectionsBefore = Recorder.ConnectionCount;
        await _gateway.ForceDisconnectAsync();
        await WaitAsync(() => Recorder.ConnectionCount > connectionsBefore && Recorder.Snapshots().Count >= 2);

        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(NodeInSessionOne, BuildNode(NodeInSessionOne)));
        await _ws.RaiseValueUpdatedAsync(BuildValueUpdate(NodeInSessionOne, newValue: false));
        await WaitAsync(() =>
            HasData(1, SessionDataKinds.Discovered) && HasData(1, SessionDataKinds.State));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _bridge.StopAsync(stop.Token);
        }
        catch
        {
        }

        await _supervisor.DisposeAsync();
        await _gateway.DisposeAsync();
    }

    public string Transcript()
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("── recorded gateway transcript ─────────────────────────────────────────────");
        sb.AppendLine($"connections={Recorder.ConnectionCount} hellos={Recorder.AcceptedHellos.Count} " +
                      $"violations={Recorder.ProtocolViolations.Count} frames={Recorder.Frames.Count}");
        foreach (var frame in Recorder.Frames)
        {
            var kind = frame.Envelope.DataKind is { } dk ? $" dataKind={dk}" : string.Empty;
            sb.AppendLine($"  session#{frame.SessionOrdinal} {frame.Type}{kind}");
        }

        foreach (var snapshot in Recorder.Snapshots().Select((s, i) => (s, i)))
        {
            sb.AppendLine($"  snapshot[{snapshot.i}] devices=[{string.Join(",", snapshot.s.Devices.Select(d => d.ExternalId))}] " +
                          $"states=[{string.Join(",", snapshot.s.States.Select(x => x.ExternalId))}]");
        }

        sb.AppendLine("────────────────────────────────────────────────────────────────────────────");
        return sb.ToString();
    }

    private bool HasData(int sessionOrdinal, string dataKind) =>
        Recorder.FramesForSession(sessionOrdinal)
                .Any(f => f.Type == SessionFrameType.Data && f.Envelope.DataKind == dataKind);

    private Task WaitAsync(Func<bool> condition) => _changed.UntilAsync(condition, "the next step of the session scenario");

    private static NodeInfo BuildNode(int nodeId) => new(
        NodeId: nodeId,
        Manufacturer: "Session Test Devices",
        Label: $"Session Test Switch {nodeId}",
        ProductId: "0x0001",
        ProductType: "0x0002",
        DeviceClass: "Binary Switch",
        Values:
        [
            new NodeValueInfo(
                CommandClass: BinarySwitchCommandClass,
                CommandClassName: "Binary Switch",
                Property: "currentValue",
                PropertyKey: null,
                Endpoint: 0,
                Label: "Current value",
                Unit: null,
                Writeable: false,
                Value: false)
        ]);

    private static NodeValueUpdatedEvent BuildValueUpdate(int nodeId, bool newValue) => new(
        nodeId,
        new NodeValueDescriptor(
            CommandClass: BinarySwitchCommandClass,
            CommandClassName: "Binary Switch",
            Property: "currentValue",
            PropertyKey: null,
            Endpoint: 0,
            NewValue: newValue,
            PrevValue: !newValue));

    private sealed class StubHealthSource : IZwaveJsHealthSource
    {
        public bool IsHealthy { get; set; }
        public bool IsCrashLooping { get; set; }
        public string? LastError { get; set; }
        public long RestartCount { get; set; }
#pragma warning disable CS0067
        public event Action? Changed;
#pragma warning restore CS0067
    }

    private sealed class InertProcessFactory : IZwaveJsServerProcessFactory
    {
        public IZwaveJsServerProcess Create() => new InertProcess();
    }

    private sealed class InertProcess : IZwaveJsServerProcess
    {
        private readonly TaskCompletionSource<int> _exited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int? Id => 1;
        public bool IsRunning => !_exited.Task.IsCompleted;
        public string? FailureCause { get; init; }
        public Task<int> ExitedTask => _exited.Task;
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken)
        {
            _exited.TrySetResult(0);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _exited.TrySetResult(0);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AlwaysListeningProbe : IZwaveJsServerHealthProbe
    {
        public Task<bool> IsListeningAsync(int port, TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(true);
    }

    private sealed class StubZwaveJsWebSocket : IZwaveJsWebSocketClient
    {
        public bool IsConnected => true;

#pragma warning disable CS0067
        public event Func<int, Task>? NodeRemoved;
        public event Func<int, Task>? NodeInterviewCompleted;
        public event Func<int, bool, Task>? NodeInterviewFailed;
        public event Func<string, Task>? Disconnected;
        public event Func<ZwaveJsInclusionEvent, Task>? InclusionProgress;
        public event Func<int, bool, Task>? NodeReachabilityChanged;
        public event Func<NodeValueUnitEvent, Task>? NodeValueUnitReported;
#pragma warning restore CS0067
        public event Func<NodeValueUpdatedEvent, Task>? NodeValueUpdated;
        public event Func<NodeAddedEvent, Task>? NodeAdded;

        public Task RaiseNodeAddedAsync(NodeAddedEvent evt) => NodeAdded?.Invoke(evt) ?? Task.CompletedTask;

        public Task RaiseValueUpdatedAsync(NodeValueUpdatedEvent evt) =>
            NodeValueUpdated?.Invoke(evt) ?? Task.CompletedTask;

        public Task ConnectAsync(Uri endpoint, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DisconnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ZwaveJsResultEnvelope> SendCommandAsync(string command, object? args, CancellationToken cancellationToken) =>
            Task.FromResult(Ok());
        public Task SetApiSchemaAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartListeningAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ZwaveJsResultEnvelope> NodeSetValueAsync(NodeSetValueArgs args, CancellationToken cancellationToken) =>
            Task.FromResult(Ok());
        public Task<ZwaveJsResultEnvelope> RefreshInfoAsync(int nodeId, CancellationToken cancellationToken) =>
            Task.FromResult(Ok());
        public Task<bool> ReadNodeAsync(int nodeId, Action<NodeInfo> applyInMessageOrder, CancellationToken cancellationToken) =>
            Task.FromResult(false);
        public Task<ZwaveJsResultEnvelope> BeginInclusionAsync(BeginInclusionArgs args, CancellationToken cancellationToken) =>
            Task.FromResult(Ok());
        public Task<ZwaveJsResultEnvelope> StopInclusionAsync(CancellationToken cancellationToken) => Task.FromResult(Ok());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static ZwaveJsResultEnvelope Ok() => new("m", true, null, null, null);
    }
}
