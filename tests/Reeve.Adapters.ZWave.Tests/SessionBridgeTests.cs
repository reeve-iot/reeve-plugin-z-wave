using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.Protocol.Session.Client;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Adapters.ZWave.TestSupport;
using Xunit;

namespace Reeve.Adapters.ZWave.Tests;

public sealed class SessionBridgeTests : IAsyncLifetime
{
    private const string InstanceId = "test-adapter";
    private const int CentralSceneCc = 0x5B;

    private readonly FakeZwaveJsWebSocketClient _ws = new();
    private readonly FakeHealthSource _health = new() { IsHealthy = true };
    private readonly SessionTestGateway _gateway = new();
    private readonly CapturingLogger<SessionBridge> _logger = new();
    private readonly ZWaveAdapterOptions _adapterOptions = new() { AdapterInstanceId = InstanceId };
    private SessionBridge _bridge = null!;
    private WorkloadSessionClient _client = null!;
    private CancellationTokenSource _cts = null!;
    private Task _clientLoop = null!;

    public async ValueTask InitializeAsync()
    {
        _ws.Changed = _gateway.Changed.Raise;
        var options = Options.Create(_adapterOptions);
        _bridge = new SessionBridge(
            _logger,
            options,
            _ws,
            supervisor: null!,
            metrics: new ZWaveMetrics(),
            transportFactory: _gateway,
            healthSource: _health);

        var sessionOptions = new WorkloadSessionOptions
        {
            GatewayUrl = new Uri($"ws://mock/ws/workloads/{InstanceId}"),
            WorkloadToken = "rwt_test",
            InstanceId = InstanceId,
            AppVersion = "1.0.0",
            SpecHash = "sha256:" + new string('a', 64),
            Protocol = new ProtocolRange(ProtocolConstants.Version, ProtocolConstants.Version)
        };

        static Task NoDelay(TimeSpan _, CancellationToken __) => Task.CompletedTask;
        _client = new WorkloadSessionClient(sessionOptions, _gateway, _bridge, observer: null, delay: NoDelay, heartbeatDelay: NoDelay);
        _bridge.AttachClientForTest(_client);

        _cts = new CancellationTokenSource();
        _clientLoop = Task.Run(() => _client.RunAsync(_cts.Token));

        await _gateway.WaitForSnapshotAsync(1, _cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _clientLoop; } catch { }
        await _client.DisposeAsync();
    }

    [Fact]
    public async Task NodeValueUpdated_PublishesDeviceStateMessage_WithZWaveCoordinatesInTelemetry()
    {
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(
            NodeId: 7,
            Args: new NodeValueDescriptor(
                CommandClass: 0x26, CommandClassName: "Switch Multilevel",
                Property: "currentValue", PropertyKey: null, Endpoint: 1,
                NewValue: 55, PrevValue: 0)));

        await _gateway.WaitUntilAsync(() => _gateway.States().Any(), _cts.Token);
        var state = _gateway.States().Single();

        state.ExternalId.Should().Be($"{InstanceId}:7", because: "the state's external id is the node source id the plugin keys on");
        state.Telemetry["commandClass"].Should().NotBeNull();
        GetInt(state.Telemetry["commandClass"]).Should().Be(0x26);
        state.Telemetry["commandClassName"].ToString().Should().Be("Switch Multilevel");
        state.Telemetry["property"].ToString().Should().Be("currentValue");
        GetInt(state.Telemetry["endpoint"]).Should().Be(1);
        GetInt(state.Telemetry["value"]).Should().Be(55);
    }

    [Fact]
    public async Task NodeValueUpdated_RoutesThroughTheDataDiscriminator_AsDeviceState()
    {
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(9, 0x25, "Switch Binary", "currentValue", null, true));

        await _gateway.WaitUntilAsync(() => _gateway.DataFrames.Any(), _cts.Token);
        var lastData = _gateway.DataFrames.Last();

        SessionDataKindOf(lastData).Should().Be("state",
            because: "a value update must serialize as the DeviceStateMessage DATA shape (telemetry object)");
    }

    [Fact]
    public async Task CentralSceneEvent_IsCarriedAsDeviceStateTelemetry_PreservingSceneAndKeyAttribute()
    {
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(
            NodeId: 12,
            Args: new NodeValueDescriptor(
                CommandClass: CentralSceneCc, CommandClassName: "Central Scene",
                Property: "scene", PropertyKey: "002", Endpoint: null,
                NewValue: 0x00 , PrevValue: null)));

        await _gateway.WaitUntilAsync(() => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:12"), _cts.Token);
        var scene = _gateway.States().Single(s => s.ExternalId == $"{InstanceId}:12");

        GetInt(scene.Telemetry["commandClass"]).Should().Be(CentralSceneCc,
            because: "the plugin distinguishes a scene event from state by the Central Scene command class");
        scene.Telemetry["property"].ToString().Should().Be("scene");
        scene.Telemetry["propertyKey"].ToString().Should().Be("002",
            because: "the scene/button number (propertyKey) must survive so the plugin can set ButtonIndex");
        GetInt(scene.Telemetry["value"]).Should().Be(0x00,
            because: "the key attribute (value) must survive so the plugin can map the gesture token");
    }

    [Fact]
    public async Task NodeAdded_PublishesDiscoveredDeviceMessage_WithVendorModelAndNodeValues()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(
            NodeId: 4,
            Node: new NodeInfo(4, "Aeotec", "MultiSensor 6", "0x0102", "0x0002", "sensor",
                Values: new[]
                {
                    new NodeValueInfo(0x31, "Multilevel Sensor", "Air temperature", null, null, "Air temperature", "°C", false, 21.5),
                })));

        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(), _cts.Token);
        var discovered = _gateway.Discovered().Single();

        discovered.ExternalId.Should().Be($"{InstanceId}:4");
        discovered.Vendor.Should().Be("Aeotec");
        discovered.Model.Should().Be("MultiSensor 6");
        discovered.FriendlyName.Should().Be("MultiSensor 6");
        discovered.Metadata.Should().ContainKey("values", because: "the plugin classifier reads the node value descriptors from metadata");
        discovered.Metadata!["values"].ToString().Should().Contain("Air temperature");
    }

    [Fact]
    public async Task NodeAdded_RoutesThroughTheDataDiscriminator_AsDiscovered()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(5, new NodeInfo(5, "Zooz", "ZSE40", null, null, null, Values: null)));

        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(), _cts.Token);
        _gateway.DataFrames.Select(SessionDataKindOf).First().Should().Be("discovered");
    }

    [Fact]
    public async Task NodeRemoved_StopsTheNodeBeingReAnnouncedOnReconnect()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(8, new NodeInfo(8, "Fibaro", "FGS-223", null, null, null, Values: null)));
        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(d => d.ExternalId == $"{InstanceId}:8"), _cts.Token);

        await _ws.RaiseNodeRemovedAsync(8);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Devices.Should().NotContain(d => d.ExternalId == $"{InstanceId}:8",
            because: "a removed node must not be re-announced by a subsequent reconnect snapshot");
    }

    [Fact]
    public async Task PublishHealthIfChanged_EmitsOnce_ThenNothingUntilStateChanges()
    {
        _health.IsHealthy = true;
        _ws.IsConnected = true;

        _bridge.PublishHealthIfChanged();
        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(), _cts.Token);
        var afterFirst = _gateway.Healths().Count;

        _bridge.PublishHealthIfChanged();
        _bridge.PublishHealthIfChanged();
        _gateway.Healths().Count.Should().Be(afterFirst,
            because: "health is emitted only on a meaningful change, never on a timer");

        _ws.IsConnected = false;
        _bridge.PublishHealthIfChanged();
        await _gateway.WaitUntilAsync(() => _gateway.Healths().Count > afterFirst, _cts.Token);
        _gateway.Healths().Count.Should().BeGreaterThan(afterFirst, because: "a status transition IS a meaningful change");
    }

    [Fact]
    public async Task Health_ReportsKeysConfiguredBoolean_NeverKeyMaterial()
    {
        _bridge.PublishHealthIfChanged();

        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(), _cts.Token);
        var health = _gateway.Healths().Last();

        health.AdapterType.Should().Be("zwave");
        health.InstanceId.Should().Be(InstanceId);
        health.Metadata.Should().ContainKey("networkKeysConfigured");
        foreach (var v in health.Metadata!.Values)
        {
            v.Should().NotMatchRegex("[0-9a-fA-F]{32}", because: "network key material must never appear in any payload");
        }
    }

    [Fact]
    public async Task BuildSnapshot_AggregatesKnownNodesAndLatestState()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(1, new NodeInfo(1, "Aeotec", "Dimmer", null, null, null, Values: null)));
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(2, new NodeInfo(2, "Zooz", "Sensor", null, null, null, Values: null)));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(1, 0x26, "Switch Multilevel", "currentValue", null, 42));

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);

        snapshot.Devices.Should().HaveCount(2, because: "every discovered node is re-announced on reconnect");
        snapshot.Devices.Select(d => d.ExternalId).Should().BeEquivalentTo(new[] { $"{InstanceId}:1", $"{InstanceId}:2" });
        snapshot.Values().Should().ContainSingle(s => s.ExternalId == $"{InstanceId}:1",
            because: "the latest telemetry per node is re-announced so a reconnect resyncs the host");
    }

    [Fact]
    public async Task BuildSnapshot_AfterRemoval_OmitsTheRemovedNode()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(3, new NodeInfo(3, "Aeotec", "Dimmer", null, null, null, Values: null)));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(3, 0x26, "Switch Multilevel", "currentValue", null, 42));
        await _ws.RaiseNodeRemovedAsync(3);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);

        snapshot.Devices.Should().NotContain(d => d.ExternalId == $"{InstanceId}:3", because: "a removed node is dropped from the snapshot sources");
        snapshot.Values().Should().NotContain(s => s.ExternalId == $"{InstanceId}:3", because: "its cached telemetry is dropped too");
    }

    [Fact]
    public async Task Reconnect_SeedCarryingAChangedValue_ReplacesTheStaleCachedValue_AndPublishesIt()
    {
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(1, 0x25, "Switch Binary", "currentValue", null, true));

        await ReconnectAsync(() => _ws.RaiseNodeAddedAsync(SeedNode(1, SeedValue(0x25, "currentValue", false))));

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        ValueText(snapshot.Values().Single(s => s.ExternalId == $"{InstanceId}:1")).Should().Be("false",
            because: "the reconnect seed carries the device's current value, which supersedes the pre-outage one");
        await _gateway.WaitUntilAsync(
            () => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:1" && ValueText(s) == "false"), _cts.Token);

        await _ws.RaiseValueUpdatedAsync(ValueUpdate(1, 0x25, "Switch Binary", "currentValue", null, true));
        snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        ValueText(snapshot.Values().Single(s => s.ExternalId == $"{InstanceId}:1")).Should().Be("true",
            because: "a live update after the reseed is newer than the seed and must win");
    }

    [Fact]
    public async Task Reconnect_SeedDoesNotOverwriteALiveUpdateThatArrivedAfterTheLinkCameBack()
    {
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(2, 0x25, "Switch Binary", "currentValue", null, false));

        await ReconnectAsync(async () =>
        {
            await _ws.RaiseValueUpdatedAsync(ValueUpdate(2, 0x25, "Switch Binary", "currentValue", null, true));
            await _ws.RaiseNodeAddedAsync(SeedNode(2, SeedValue(0x25, "currentValue", false)));
        });

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        ValueText(snapshot.Values().Single(s => s.ExternalId == $"{InstanceId}:2")).Should().Be("true",
            because: "an update received after the link came back is newer than the dump and must not be rolled back");
    }

    [Fact]
    public async Task Reconnect_SeedCarryingNullForAValue_DropsItsStaleState_AndKeepsTheOthers()
    {
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(3, 0x26, "Switch Multilevel", "currentValue", null, 50));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(3, 0x25, "Switch Binary", "currentValue", null, true));
        await _gateway.WaitUntilAsync(() => _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:3") >= 2, _cts.Token);
        var publishedBefore = _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:3" && GetInt(s.Telemetry["commandClass"]) == 0x25);

        await ReconnectAsync(() => _ws.RaiseNodeAddedAsync(
            SeedNode(3, SeedValue(0x26, "currentValue", 70), SeedValue(0x25, "currentValue", null))));

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        var states = snapshot.Values().Where(s => s.ExternalId == $"{InstanceId}:3").ToList();
        states.Should().ContainSingle(because: "a value the controller no longer reports must not keep replaying");
        GetInt(states[0].Telemetry["commandClass"]).Should().Be(0x26);
        ValueText(states[0]).Should().Be("70");
        _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:3" && GetInt(s.Telemetry["commandClass"]) == 0x25)
            .Should().Be(publishedBefore, because: "an unknown value is dropped, not re-announced");
    }

    [Fact]
    public async Task Reconnect_SeedLackingOrNullingAValueWrittenAfterTheLinkCameBack_KeepsThatValue()
    {
        await ReconnectAsync(async () =>
        {
            await _ws.RaiseValueUpdatedAsync(ValueUpdate(5, 0x25, "Switch Binary", "currentValue", null, true));
            await _ws.RaiseValueUpdatedAsync(ValueUpdate(5, 0x26, "Switch Multilevel", "currentValue", null, 50));
            await _ws.RaiseNodeAddedAsync(SeedNode(5, SeedValue(0x26, "currentValue", null)));
        });

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Values().Where(s => s.ExternalId == $"{InstanceId}:5").Select(s => GetInt(s.Telemetry["commandClass"]))
            .Should().BeEquivalentTo(new[] { 0x25, 0x26 },
                because: "values reported after the connect are newer than the dump, whether it omits or nulls them");
    }

    [Fact]
    public async Task NodeAdded_PublishesItsDumpValuesImmediately_WithoutWaitingForTheNextRepublishTick()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(6, SeedValue(0x25, "currentValue", true)));

        await _gateway.WaitUntilAsync(
            () => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:6" && ValueText(s) == "true"), _cts.Token);
    }

    [Theory]
    [InlineData(0x63, "User Code", "userCode")]
    [InlineData(0x63, "User Code", "adminCode")]
    [InlineData(0x83, "User Credential", "credential")]
    public async Task Lock_codes_and_credentials_are_never_published_or_cached(int cc, string ccName, string property)
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(5, SeedValue(cc, property, "1234"), SeedValue(0x80, "level", 90)));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(5, cc, ccName, property, "1", "4321"));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(5, 0x80, "Battery", "level", null, 80));

        await _gateway.WaitUntilAsync(
            () => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:5" && ValueText(s) == "80"), _cts.Token);
        _gateway.States().Should().NotContain(s => GetInt(s.Telemetry["commandClass"]) == cc,
            because: "a lock's codes are physical-access secrets and must not reach device state on the host");
        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Values().Should().NotContain(s => GetInt(s.Telemetry["commandClass"]) == cc);
    }

    [Fact]
    public async Task Seed_NeverCachesAMomentaryEvent()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(4, SeedValue(CentralSceneCc, "scene", 1)));

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Values().Should().NotContain(s => s.ExternalId == $"{InstanceId}:4",
            because: "a momentary scene event has no steady value to re-announce");
    }

    [Fact]
    public async Task HandleCommand_SetValue_ForwardsNodeSetValue_AndReturnsSuccessWithCorrelation()
    {
        _ws.IsConnected = true;
        _ws.NextResult = new ZwaveJsResultEnvelope("m", true, null, null, null);
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(
            InstanceId, correlationId, NodeId: 6, CommandClassName: "Switch Binary",
            CommandClass: 0x25, Endpoint: null, Property: "targetValue", PropertyKey: null, Value: true));

        var response = await _gateway.SendCommandAsync(
            new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, payload), _cts.Token);

        response.Success.Should().BeTrue();
        response.CorrelationId.Should().Be(correlationId, because: "the response must preserve the caller's correlation id");
        _ws.LastSetValue.Should().NotBeNull();
        _ws.LastSetValue!.NodeId.Should().Be(6);
        _ws.LastSetValue.ValueId.CommandClass.Should().Be(0x25);
        _ws.LastSetValue.ValueId.Property.Should().Be("targetValue");
        _ws.LastSetValue.ValueId.Endpoint.Should().BeNull("an omitted zwave-js endpoint selects the root value");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(5, false)]
    [InlineData(254, true)]
    [InlineData(255, true)]
    public async Task HandleCommand_SetValue_FailsWhenZwaveJsReportsThatTheNodeDidNotTakeTheValue(int status, bool taken)
    {
        _ws.SetValueResponder = _ => new ZwaveJsResultEnvelope(
            "m", true, new JsonObject { ["result"] = new JsonObject { ["status"] = status, ["message"] = "detail" } }, null, null);
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(InstanceId, correlationId, 6, "Binary Switch", 0x25, null, "targetValue", null, true));

        var response = await _bridge.HandleCommandAsync(new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, payload), _cts.Token);

        response.Success.Should().Be(taken);
        response.ErrorCode.Should().Be(taken ? null : ZwaveErrorCodes.SetValueFailed);
    }

    [Fact]
    public async Task HandleCommand_SetValue_WhenWsDisconnected_FailsGracefully()
    {
        _ws.IsConnected = false;
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveCommandEnvelope(
            InstanceId, correlationId, 6, "Switch Binary", 0x25, null, "targetValue", null, true));

        var response = await _gateway.SendCommandAsync(
            new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, payload), _cts.Token);

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
    }

    [Fact]
    public async Task HandleCommand_Control_BeginInclusion_ForwardsToWsClient()
    {
        _bridge.SetDiscoveryReadyForTest();
        _ws.NextResult = new ZwaveJsResultEnvelope("m", true, null, null, null);
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveControlCommand(InstanceId, correlationId, "begin_inclusion", null, "Insecure"));

        var response = await _gateway.SendCommandAsync(
            new AdapterCommand(SessionBridge.ControlCommandKind, correlationId, payload), _cts.Token);

        response.Success.Should().BeTrue();
        response.CorrelationId.Should().Be(correlationId);
        _ws.LastControlAction.Should().Be("begin_inclusion");
    }

    [Fact]
    public async Task A_central_scene_notification_is_published_but_never_kept_for_the_snapshot()
    {
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(21,
            new NodeValueDescriptor(CentralSceneCc, "Central Scene", "scene", "001", null, 0, null),
            IsMomentary: true));

        await _gateway.WaitUntilAsync(() => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:21"), _cts.Token);
        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);

        snapshot.Values().Should().NotContain(s => s.ExternalId == $"{InstanceId}:21",
            "a value notification is an event, so a reconnect must not replay it");
    }

    [Fact]
    public async Task A_value_notification_of_another_command_class_is_not_forwarded()
    {
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(22,
            new NodeValueDescriptor(0x26, "Multilevel Switch", "event", null, null, 1, null),
            IsMomentary: true));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(23, 0x25, "Switch Binary", "currentValue", null, true));

        await _gateway.WaitUntilAsync(() => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:23"), _cts.Token);

        _gateway.States().Should().NotContain(s => s.ExternalId == $"{InstanceId}:22",
            "the plugin would store a level-change or Basic event as the device's state");
    }

    [Fact]
    public async Task HandleCommand_Control_S2InclusionWithoutKeys_IsRefused()
    {
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveControlCommand(InstanceId, correlationId, "begin_inclusion", null, "SecurityS2"));

        var response = await _gateway.SendCommandAsync(
            new AdapterCommand(SessionBridge.ControlCommandKind, correlationId, payload), _cts.Token);

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.S2InclusionDisabled,
            because: "S2 inclusion must be refused when no network keys are configured (the boolean is the only key surface)");
        _ws.LastControlAction.Should().BeNull(because: "the refusal happens BEFORE any zwave-js call");
    }

    [Fact]
    public async Task RefreshInfo_waits_for_matching_completed_event_and_returns_updated_node()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(7, "Old", endpoint: 1));
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = (nodeId, _) =>
            Task.FromResult<NodeInfo?>(NodeInfo(nodeId, "Updated", endpoint: 2).Node);

        var response = await RefreshCommandAsync(7);

        response.Success.Should().BeTrue();
        var discovery = JsonSerializer.Deserialize<ZwaveDiscoveryEnvelope>(response.PayloadJson!);
        discovery!.Label.Should().Be("Updated");
        discovery.Values!.Select(v => v.Endpoint).Should().Equal(2);
    }

    [Fact]
    public async Task RefreshInfo_publishes_the_refreshed_node_so_every_replica_learns_it()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(17, "Old", endpoint: 1));
        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(d => d.ExternalId == $"{InstanceId}:17"), _cts.Token);
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseNodeAddedAsync(NodeInfo(nodeId, "Updated", endpoint: 2));
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = (nodeId, _) =>
            Task.FromResult<NodeInfo?>(NodeInfo(nodeId, "Updated", endpoint: 2).Node);

        var response = await RefreshCommandAsync(17);

        response.Success.Should().BeTrue();
        await _gateway.WaitUntilAsync(
            () => _gateway.Discovered().Any(d => d.ExternalId == $"{InstanceId}:17" && d.Model == "Updated"), _cts.Token);
    }

    [Fact]
    public async Task RefreshInfo_continues_after_interview_failed_event_until_completed_event()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(14, "Old", endpoint: 1));
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewFailedAsync(nodeId);
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = (nodeId, _) =>
            Task.FromResult<NodeInfo?>(NodeInfo(nodeId, "Recovered", endpoint: 2).Node);

        var response = await RefreshCommandAsync(14);

        response.Success.Should().BeTrue();
        JsonSerializer.Deserialize<ZwaveDiscoveryEnvelope>(response.PayloadJson!)!.Label.Should().Be("Recovered");
    }

    [Fact]
    public async Task RefreshInfo_interview_failed_does_not_commit_partial_node_update()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(8, "Old", endpoint: 1));
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseNodeAddedAsync(NodeInfo(nodeId, "Partial", endpoint: 2));
            await _ws.RaiseInterviewFailedAsync(nodeId, isFinal: true);
            return Ok();
        };

        var response = await RefreshCommandAsync(8);
        var snapshot = await _bridge.BuildSnapshotAsync(_cts.Token);

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
        snapshot.Devices.Single(d => d.ExternalId == $"{InstanceId}:8").Model.Should().Be("Old");
    }

    [Fact]
    public async Task RefreshInfo_final_interview_failure_answers_not_ready_without_waiting_for_the_timeout()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(15, "Old", endpoint: 1));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.RefreshResponder = (_, _) =>
        {
            sent.TrySetResult();
            return Task.FromResult(Ok());
        };

        var request = RefreshCommandAsync(15);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await _ws.RaiseInterviewFailedAsync(15, isFinal: true);
        var response = await request.WaitAsync(TimeSpan.FromSeconds(5));

        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
    }

    [Fact]
    public async Task Discovery_values_carry_the_latest_reported_value_not_the_cached_dump()
    {
        await _ws.RaiseNodeAddedAsync(NodeInfo(16, "Relay", endpoint: 1));
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(16,
            new NodeValueDescriptor(0x25, "Switch Binary", "currentValue", null, 1, true, false)));

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);

        var values = (string)snapshot.Devices.Single(d => d.ExternalId == $"{InstanceId}:16").Metadata![ZWaveDiscoveryMetadataKeys.Values];
        JsonSerializer.Deserialize<List<ZwaveNodeValueDescriptor>>(values)!.Single().CurrentValue.Should().BeOfType<JsonElement>()
            .Which.GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Discovery_and_snapshot_carry_only_the_command_classes_the_plugin_maps_while_live_updates_still_flow()
    {
        const int configurationCc = 0x70;
        const int manufacturerSpecificCc = 0x72;
        await _ws.RaiseNodeAddedAsync(SeedNode(41,
            SeedValue(0x25, "currentValue", true),
            SeedValue(configurationCc, "5", 1),
            SeedValue(manufacturerSpecificCc, "manufacturerId", 134)));
        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(d => d.ExternalId == $"{InstanceId}:41"), _cts.Token);
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(41, configurationCc, "Configuration", "5", null, 2));
        await _gateway.WaitUntilAsync(
            () => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:41" && GetInt(s.Telemetry["commandClass"]) == configurationCc),
            _cts.Token);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);

        static IEnumerable<int> DescribedClasses(DiscoveredDeviceMessage device) =>
            JsonSerializer.Deserialize<List<ZwaveNodeValueDescriptor>>(device.Metadata![ZWaveDiscoveryMetadataKeys.Values] switch
            {
                JsonElement element => element.GetString()!,
                var text => (string)text,
            })!.Select(v => v.CommandClass);
        DescribedClasses(_gateway.Discovered().Last(d => d.ExternalId == $"{InstanceId}:41")).Should().Equal(0x25);
        DescribedClasses(snapshot.Devices.Single(d => d.ExternalId == $"{InstanceId}:41")).Should().Equal(0x25);
        snapshot.Values().Where(s => s.ExternalId == $"{InstanceId}:41").Select(s => GetInt(s.Telemetry["commandClass"]))
            .Should().Equal(new[] { 0x25 }, because: "a value no plugin rule reads only makes the reconnect frame larger");
    }

    [Fact]
    public async Task Node_added_after_interview_failure_stays_suppressed_until_completion()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(13, "Old", endpoint: 1));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRefresh = new TaskCompletionSource<ZwaveJsResultEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.RefreshResponder = (_, _) =>
        {
            sent.TrySetResult();
            return finishRefresh.Task;
        };

        var request = RefreshCommandAsync(13);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await _ws.RaiseInterviewFailedAsync(13);
        await _ws.RaiseNodeAddedAsync(NodeInfo(13, "Partial", endpoint: 2));
        var beforeCleanup = await _bridge.BuildSnapshotAsync(_cts.Token);
        beforeCleanup.Devices.Single(d => d.ExternalId == $"{InstanceId}:13").Model.Should().Be("Old");

        await _ws.RaiseInterviewCompletedAsync(13);
        finishRefresh.TrySetResult(Ok());
        var response = await request.WaitAsync(TimeSpan.FromSeconds(1));
        response.Success.Should().BeTrue();
        var afterCleanup = await _bridge.BuildSnapshotAsync(_cts.Token);
        afterCleanup.Devices.Single(d => d.ExternalId == $"{InstanceId}:13").Model.Should().Be("Partial");
    }

    [Fact]
    public async Task RefreshInfo_timeout_cleans_waiter_for_later_request()
    {
        _bridge.SetDiscoveryReadyForTest();
        _bridge.RefreshInterviewTimeout = TimeSpan.FromMilliseconds(40);
        await _ws.RaiseNodeAddedAsync(NodeInfo(9, "Old", endpoint: 1));
        _ws.RefreshResponder = (_, _) => Task.FromResult(Ok());

        var timedOut = await RefreshCommandAsync(9);

        timedOut.Success.Should().BeFalse();
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseNodeAddedAsync(NodeInfo(nodeId, "Recovered", endpoint: 2));
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        var recovered = await RefreshCommandAsync(9);

        recovered.Success.Should().BeTrue();
        JsonSerializer.Deserialize<ZwaveDiscoveryEnvelope>(recovered.PayloadJson!)!.Label.Should().Be("Recovered");
    }

    [Fact]
    public async Task RefreshInfo_node_removal_cancels_the_matching_waiter()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(10, "Old", endpoint: 1));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.RefreshResponder = async (_, token) =>
        {
            sent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Ok();
        };

        var request = RefreshCommandAsync(10);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await _ws.RaiseNodeRemovedAsync(10);

        var response = await request.WaitAsync(TimeSpan.FromSeconds(1));
        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
    }

    [Fact]
    public async Task RefreshInfo_disconnect_cancels_the_matching_waiter()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(11, "Old", endpoint: 1));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.RefreshResponder = async (_, token) =>
        {
            sent.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return Ok();
        };

        var request = RefreshCommandAsync(11);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await _ws.RaiseDisconnectedAsync("test disconnect");

        var response = await request.WaitAsync(TimeSpan.FromSeconds(1));
        response.Success.Should().BeFalse();
        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
    }

    [Fact]
    public async Task RefreshInfo_node_removed_during_fresh_read_is_not_resurrected()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(12, "Old", endpoint: 1));
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = async (nodeId, _) =>
        {
            readStarted.TrySetResult();
            await releaseRead.Task;
            return NodeInfo(nodeId, "Stale", endpoint: 2).Node;
        };

        var request = RefreshCommandAsync(12);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(1));
        await _ws.RaiseNodeRemovedAsync(12);
        releaseRead.TrySetResult();

        var response = await request.WaitAsync(TimeSpan.FromSeconds(1));
        var snapshot = await _bridge.BuildSnapshotAsync(_cts.Token);
        response.Success.Should().BeFalse();
        snapshot.Devices.Should().NotContain(device => device.ExternalId == $"{InstanceId}:12");
    }

    [Fact]
    public async Task A_refresh_cancelled_after_the_interview_completed_keeps_the_interviewed_node()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(18, "Old", endpoint: 1));
        using var sessionDrop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            await _ws.RaiseNodeAddedAsync(NodeInfo(nodeId, "Interviewed", endpoint: 2));
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = async (_, token) =>
        {
            sessionDrop.Cancel();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        };
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveControlCommand(InstanceId, correlationId, "refresh_info", 18, null));

        await FluentActions.Awaiting(() => _bridge.HandleCommandAsync(
                new AdapterCommand(SessionBridge.ControlCommandKind, correlationId, payload), sessionDrop.Token).AsTask())
            .Should().ThrowAsync<OperationCanceledException>();

        var snapshot = await _bridge.BuildSnapshotAsync(_cts.Token);
        snapshot.Devices.Single(d => d.ExternalId == $"{InstanceId}:18").Model.Should().Be("Interviewed",
            "zwave-js finished the interview, so the old description must not outlive the cancelled request");
        await _gateway.WaitUntilAsync(
            () => _gateway.Discovered().Any(d => d.ExternalId == $"{InstanceId}:18" && d.Model == "Interviewed"), _cts.Token);
    }

    [Fact]
    public async Task A_node_event_right_after_a_refresh_is_not_replaced_by_the_refreshed_data()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(NodeInfo(19, "Old", endpoint: 1));
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = (nodeId, _) => Task.FromResult<NodeInfo?>(NodeInfo(nodeId, "Refreshed", endpoint: 2).Node);
        _ws.AfterNodeRead = () => _ws.RaiseNodeAddedAsync(NodeInfo(19, "Newer", endpoint: 3));

        (await RefreshCommandAsync(19)).Success.Should().BeTrue();

        var snapshot = await _bridge.BuildSnapshotAsync(_cts.Token);
        snapshot.Devices.Single(d => d.ExternalId == $"{InstanceId}:19").Model.Should().Be("Newer");
    }

    [Fact]
    public async Task A_refreshed_node_brings_the_units_of_its_values()
    {
        _bridge.SetDiscoveryReadyForTest();
        await _ws.RaiseNodeAddedAsync(SeedNode(24));
        _ws.RefreshResponder = async (nodeId, _) =>
        {
            await _ws.RaiseInterviewCompletedAsync(nodeId);
            return Ok();
        };
        _ws.CurrentNodeInfoResponder = (_, _) => Task.FromResult<NodeInfo?>(
            SeedNode(24, new NodeValueInfo(0x31, "Multilevel Sensor", "Air temperature", null, 0, "Air temperature", "°F", false, 68)).Node);

        var response = await RefreshCommandAsync(24);

        JsonSerializer.Deserialize<ZwaveDiscoveryEnvelope>(response.PayloadJson!)!.Values!.Single().Unit.Should().Be("°F");
    }

    private Task<AdapterCommandResponse> RefreshCommandAsync(int nodeId)
    {
        var correlationId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new ZwaveControlCommand(InstanceId, correlationId, "refresh_info", nodeId, null));
        return _bridge.HandleCommandAsync(new AdapterCommand(SessionBridge.ControlCommandKind, correlationId, payload), _cts.Token).AsTask();
    }

    private static NodeAddedEvent NodeInfo(int nodeId, string label, int endpoint) => new(nodeId,
        new NodeInfo(nodeId, "Maker", label, "product", "type", "class",
        [new NodeValueInfo(0x25, "Switch Binary", "currentValue", null, endpoint, label, null, true, false)]));

    private static ZwaveJsResultEnvelope Ok() => new("m", true, null, null, null);

    [Fact]
    public async Task HandleCommand_UnknownKind_ReturnsUnsuccessful_WithCorrelation_NeverThrows()
    {
        var correlationId = Guid.NewGuid();

        var response = await _gateway.SendCommandAsync(
            new AdapterCommand("zwave.not_a_command", correlationId, "{}"), _cts.Token);

        response.Success.Should().BeFalse();
        response.CorrelationId.Should().Be(correlationId);
        response.ErrorCode.Should().Be("unknown_command");
    }

    [Fact]
    public async Task CentralSceneEvent_IsNotRetainedInSnapshot_SoAReconnectDoesNotReAnnounceAButtonPress()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(12, new NodeInfo(12, "Aeotec", "WallMote", null, null, null, Values: null)));
        await _gateway.WaitUntilAsync(() => _gateway.Discovered().Any(), _cts.Token);

        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(
            NodeId: 12,
            Args: new NodeValueDescriptor(
                CommandClass: CentralSceneCc, CommandClassName: "Central Scene",
                Property: "scene", PropertyKey: "002", Endpoint: null,
                NewValue: 0x00, PrevValue: null)));

        await _gateway.WaitUntilAsync(() => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:12"), _cts.Token);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Values().Should().NotContain(
            s => s.ExternalId == $"{InstanceId}:12" && GetInt(s.Telemetry["commandClass"]) == CentralSceneCc,
            because: "a momentary scene event is transient — it must never be retained in the reconnect snapshot");
    }

    [Fact]
    public async Task LatestState_KeyedByCommandClass_TwoCCsWithSameProperty_DoNotCollide()
    {
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(20, new NodeValueDescriptor(
            CommandClass: 0x31, CommandClassName: "Multilevel Sensor", Property: "value", PropertyKey: null, Endpoint: 0, NewValue: 21, PrevValue: null)));
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(20, new NodeValueDescriptor(
            CommandClass: 0x32, CommandClassName: "Meter", Property: "value", PropertyKey: null, Endpoint: 0, NewValue: 42, PrevValue: null)));

        await _gateway.WaitUntilAsync(() => _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:20") >= 2, _cts.Token);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        var node20States = snapshot.Values().Where(s => s.ExternalId == $"{InstanceId}:20").ToList();

        node20States.Should().HaveCount(2, because: "two distinct command classes with the same property must NOT collide in the snapshot cache");
        node20States.Select(s => GetInt(s.Telemetry["commandClass"])).Should().BeEquivalentTo(new[] { 0x31, 0x32 });
    }

    [Fact]
    public async Task NodeRemoved_DropsNodeFromSnapshot_AndPublishesOneNodeRemovedFrame()
    {
        await _ws.RaiseNodeAddedAsync(new NodeAddedEvent(30, new NodeInfo(30, "Fibaro", "FGS-223", null, null, null, Values: null)));
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(30, 0x25, "Switch Binary", "currentValue", null, true));
        await _gateway.WaitUntilAsync(() => _gateway.Statuses().Any() && _gateway.States().Any(), _cts.Token);
        var statusesBefore = _gateway.Statuses().Count;

        await _ws.RaiseNodeRemovedAsync(30);

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Devices.Should().NotContain(d => d.ExternalId == $"{InstanceId}:30", because: "a removed node is dropped from the snapshot sources");
        snapshot.States.Should().NotContain(s => s.ExternalId == $"{InstanceId}:30", because: "its cached telemetry is dropped too");

        await _gateway.WaitUntilAsync(() => _gateway.Statuses().Any(s => s.Telemetry.ContainsKey(ZWaveStateTelemetryKeys.NodeRemoved)), _cts.Token);
        _gateway.Statuses().Skip(statusesBefore).Should().ContainSingle()
            .Which.Should().Match<DeviceStateMessage>(s => s.ExternalId == $"{InstanceId}:30"
                && s.Telemetry.Count == 1 && s.Telemetry.ContainsKey(ZWaveStateTelemetryKeys.NodeRemoved),
                because: "the plugin marks the excluded node's device unavailable from this frame");
    }

    [Fact]
    public async Task A_seed_failure_after_connect_tears_the_socket_down_retries_and_never_reports_online()
    {
        _ws.IsConnected = false;
        _ws.OnStartListening = () => throw new InvalidOperationException("node dump could not be parsed");

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = _bridge.RunAdapterLoopAsync(loopCts.Token);
        await _gateway.WaitUntilAsync(() => _ws.ConnectCalls >= 2 && _gateway.Healths().Any(), _cts.Token);
        loopCts.Cancel();
        await loop;

        _ws.DisconnectCalls.Should().BeGreaterThanOrEqualTo(1, "a session that failed after connect must be torn down");
        _ws.IsConnected.Should().BeFalse();
        _gateway.Healths().Should().NotBeEmpty().And.OnlyContain(h => h.Status != AdapterStatus.Online,
            "health must not say Online while the zwave-js session is broken");
    }

    [Fact]
    public async Task A_dropped_socket_reports_degraded_at_once()
    {
        _bridge.SetDiscoveryReadyForTest();
        _ws.IsConnected = true;
        _bridge.PublishHealthIfChanged();
        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(h => h.Status == AdapterStatus.Online), _cts.Token);

        _ws.IsConnected = false;
        await _ws.RaiseDisconnectedAsync("receive loop failed");

        await _gateway.WaitUntilAsync(() => _gateway.Healths().Last().Status == AdapterStatus.Degraded, _cts.Token);
    }

    [Fact]
    public async Task A_persistent_seed_failure_keeps_backing_off_even_when_teardown_reports_a_drop()
    {
        var time = new FakeTimeProvider();
        var ws = new FakeZwaveJsWebSocketClient
        {
            IsConnected = false,
            RaiseDisconnectedOnDisconnect = true,
            OnStartListening = () => throw new InvalidOperationException("node dump could not be parsed"),
            Changed = _gateway.Changed.Raise,
        };
        var bridge = new SessionBridge(NullLogger<SessionBridge>.Instance, Options.Create(_adapterOptions), ws, supervisor: null!,
            new ZWaveMetrics(), healthSource: _health, timeProvider: time);

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = bridge.RunAdapterLoopAsync(loopCts.Token);
        time.Advance(TimeSpan.FromMilliseconds(99));
        ws.ConnectCalls.Should().Be(1, "a drop raised by the adapter's own teardown must not cut the 100 ms backoff short");
        time.Advance(TimeSpan.FromMilliseconds(1));
        await _gateway.WaitUntilAsync(() => ws.ConnectCalls == 2 && ws.DisconnectCalls == 2, _cts.Token);
        loopCts.Cancel();
        await loop;
    }

    [Fact]
    public async Task Cached_state_is_never_re_sent_on_a_timer()
    {
        _adapterOptions.StatePublishInterval = TimeSpan.FromMilliseconds(1);
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(7, 0x25, "Switch Binary", "currentValue", null, true));
        _ws.IsConnected = false;
        _ws.OnStartListening = () => throw new InvalidOperationException("node dump could not be parsed");

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = Task.Run(() => _bridge.RunAdapterLoopAsync(loopCts.Token));
        await _gateway.WaitUntilAsync(() => _ws.ConnectCalls >= 3, _cts.Token);
        loopCts.Cancel();
        await loop;
        await _ws.RaiseValueUpdatedAsync(ValueUpdate(8, 0x25, "Switch Binary", "currentValue", null, true));
        await _gateway.WaitUntilAsync(() => _gateway.States().Any(s => s.ExternalId == $"{InstanceId}:8"), _cts.Token);

        _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:7").Should().Be(1,
            "the reconnect snapshot re-establishes ground truth; a timed re-send of every cached value only floods the session");
    }

    [Fact]
    public async Task A_connected_session_that_has_not_replayed_its_nodes_is_not_online()
    {
        _ws.IsConnected = true;

        _bridge.PublishHealthIfChanged();

        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(), _cts.Token);
        _gateway.Healths().Last().Status.Should().NotBe(AdapterStatus.Online);
    }

    [Fact]
    public async Task A_node_zwave_js_marks_dead_is_reported_unreachable_until_it_is_alive_again()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(50));

        await _ws.RaiseNodeReachabilityChangedAsync(50, reachable: false);
        (await ReachableInSnapshotAsync(50)).Should().BeFalse();
        await _ws.RaiseNodeReachabilityChangedAsync(50, reachable: true);
        (await ReachableInSnapshotAsync(50)).Should().BeTrue();

        await _gateway.WaitUntilAsync(() => _gateway.Statuses().Count(s => s.ExternalId == $"{InstanceId}:50") >= 3, _cts.Token);
        _gateway.Statuses().Where(s => s.ExternalId == $"{InstanceId}:50").Select(Reachable).Should().Equal(true, false, true);
    }

    [Fact]
    public async Task A_node_that_is_already_dead_when_the_adapter_connects_is_unreachable()
    {
        var node = SeedNode(51);

        await _ws.RaiseNodeAddedAsync(node with { Node = node.Node with { IsDead = true } });

        (await ReachableInSnapshotAsync(51)).Should().BeFalse();
    }

    [Fact]
    public async Task A_dead_node_without_values_after_a_restart_is_only_reported_unreachable()
    {
        var node = SeedNode(60);

        await _ws.RaiseNodeAddedAsync(node with { Node = node.Node with { AwaitsContact = true } });
        (await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token)).States.Should().BeEmpty("zwave-js has not decided yet whether the node answers");
        await _ws.RaiseNodeReachabilityChangedAsync(60, reachable: false);

        await _gateway.WaitUntilAsync(() => _gateway.Statuses().Any(), _cts.Token);
        Reachable(_gateway.Statuses().Single()).Should().BeFalse();
        _gateway.Discovered().Should().BeEmpty("a description without values would take the device its type");
        (await ReachableInSnapshotAsync(60)).Should().BeFalse();
        (await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token)).Devices.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_dead_node_that_was_not_described_is_named_in_the_log(bool deadWhenListed)
    {
        var node = SeedNode(62);

        await _ws.RaiseNodeAddedAsync(node with { Node = node.Node with { AwaitsContact = true, IsDead = deadWhenListed } });
        if (!deadWhenListed) await _ws.RaiseNodeReachabilityChangedAsync(62, reachable: false);

        _logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
            .Which.Message.Should().StartWith("Z-Wave node 62 is dead");
    }

    [Fact]
    public async Task A_dead_node_that_is_described_is_not_logged_as_missing()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(63));

        await _ws.RaiseNodeReachabilityChangedAsync(63, reachable: false);

        _logger.Entries.Should().NotContain(entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_known_node_keeps_its_description_until_zwave_js_reaches_it_again()
    {
        await _ws.RaiseNodeAddedAsync(NodeInfo(61, "Known", endpoint: 1));
        var node = SeedNode(61);

        await _ws.RaiseNodeAddedAsync(node with { Node = node.Node with { AwaitsContact = true, IsDead = true } });

        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        snapshot.Devices.Single().Model.Should().Be("Known");
        (await ReachableInSnapshotAsync(61)).Should().BeFalse();
        await _ws.RaiseNodeAddedAsync(NodeInfo(61, "Answered", endpoint: 1));
        (await ReachableInSnapshotAsync(61)).Should().BeTrue();
    }

    [Fact]
    public async Task A_lost_controller_is_reported_with_its_cause_and_makes_every_node_unreachable()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(52));
        var awaitingContact = SeedNode(53);
        await _ws.RaiseNodeAddedAsync(awaitingContact with { Node = awaitingContact.Node with { AwaitsContact = true } });
        _bridge.SetDiscoveryReadyForTest();
        _bridge.PublishHealthIfChanged();

        _health.IsHealthy = false;
        _health.LastError = "Failed to open the serial port (ZW0100)";
        _bridge.PublishHealthIfChanged();

        await _gateway.WaitUntilAsync(() => ControllerReports().Count >= 2, _cts.Token);
        ControllerReports().Select(report => GetBool(report.Telemetry[ZWaveStateTelemetryKeys.ControllerReady])).Should().Equal(true, false);
        ControllerReports()[^1].Telemetry[ZWaveStateTelemetryKeys.ControllerError].ToString().Should().Be("Failed to open the serial port (ZW0100)");
        (await ReachableInSnapshotAsync(52)).Should().BeFalse();
        (await ReachableInSnapshotAsync(53)).Should().BeFalse();
    }

    [Fact]
    public async Task A_starting_adapter_does_not_report_its_controller_as_lost()
    {
        _health.IsHealthy = false;

        _bridge.PublishHealthIfChanged();

        await _gateway.WaitUntilAsync(() => _gateway.Healths().Any(), _cts.Token);
        ControllerReports().Should().BeEmpty();
    }

    [Fact]
    public async Task A_value_carries_the_unit_zwave_js_reported_last()
    {
        await _ws.RaiseNodeAddedAsync(SeedNode(53, new NodeValueInfo(0x31, "Multilevel Sensor", "Air temperature", null, 0, "Air temperature", "°C", false, 20)));

        await _ws.RaiseNodeValueUnitReportedAsync(new NodeValueUnitEvent(53, 0x31, "Air temperature", null, 0, "°F"));
        await _ws.RaiseValueUpdatedAsync(new NodeValueUpdatedEvent(53, new NodeValueDescriptor(0x31, "Multilevel Sensor", "Air temperature", null, 0, 68, 20)));

        await _gateway.WaitUntilAsync(() => _gateway.States().Count(s => s.ExternalId == $"{InstanceId}:53") >= 2, _cts.Token);
        _gateway.States().Select(s => s.Telemetry["unit"].ToString()).Should().Equal("°C", "°F");
        _gateway.Discovered().Should().HaveCount(2, "the plugin converts a setpoint command by the unit in the discovery frame");
    }

    [Fact]
    public async Task A_command_zwave_js_never_answered_is_reported_as_timed_out()
    {
        _ws.SetValueCompletion = _ => throw new ZwaveJsProtocolException("no answer", ZwaveErrorCodes.CommandTimedOut);

        var response = await _gateway.SendCommandAsync(SetValue(54), _cts.Token);

        response.ErrorCode.Should().Be(ZwaveErrorCodes.CommandTimedOut);
        response.ErrorMessage.Should().Contain("Node 54 did not answer");
    }

    [Fact]
    public async Task A_command_in_flight_ends_when_the_session_stops()
    {
        _ws.SetValueCompletion = async cancellationToken =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("unreachable");
        };
        using var stopping = new CancellationTokenSource();
        var command = _bridge.HandleCommandAsync(SetValue(55), stopping.Token).AsTask();

        await stopping.CancelAsync();

        await FluentActions.Awaiting(() => command).Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_command_without_a_controller_is_refused_with_the_cause()
    {
        _ws.IsConnected = false;
        _health.LastError = "Failed to open the serial port (ZW0100)";

        var response = await _gateway.SendCommandAsync(SetValue(56), _cts.Token);

        response.ErrorCode.Should().Be(ZwaveErrorCodes.ZwaveJsServerNotReady);
        response.ErrorMessage.Should().Contain("Failed to open the serial port (ZW0100)");
    }

    [Fact]
    public async Task A_connection_lost_during_a_command_says_the_command_may_have_been_carried_out()
    {
        _ws.SetValueCompletion = _ => throw new ZwaveJsProtocolException("WebSocket disconnected: remote_closed", "websocket_disconnected");

        var response = await _gateway.SendCommandAsync(SetValue(57), _cts.Token);

        response.ErrorMessage.Should().Contain("may still have been carried out");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_failure_without_a_message_names_its_code(string? message)
    {
        _ws.NextResult = new ZwaveJsResultEnvelope("m", false, null, "node_not_found", message);

        var response = await _gateway.SendCommandAsync(SetValue(58), _cts.Token);

        response.ErrorMessage.Should().Contain("node_not_found");
    }

    [Fact]
    public async Task A_new_cause_from_the_supervisor_is_reported_at_once()
    {
        var bridge = new SessionBridge(NullLogger<SessionBridge>.Instance, Options.Create(_adapterOptions),
            new FakeZwaveJsWebSocketClient { IsConnected = false }, supervisor: null!, new ZWaveMetrics(), healthSource: _health, timeProvider: new FakeTimeProvider());
        bridge.AttachClientForTest(_client);
        _health.IsHealthy = false;
        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = bridge.RunAdapterLoopAsync(loopCts.Token);

        _health.LastError = "Failed to open the serial port (ZW0100)";
        _health.RaiseChanged();

        await _gateway.WaitUntilAsync(() => ControllerReports().Count > 0, _cts.Token);
        ControllerReports()[0].Telemetry[ZWaveStateTelemetryKeys.ControllerError].ToString().Should().Contain("ZW0100");
        await loopCts.CancelAsync();
        await loop;
    }

    private static AdapterCommand SetValue(int nodeId)
    {
        var correlationId = Guid.NewGuid();
        return new AdapterCommand(SessionBridge.SetValueCommandKind, correlationId, JsonSerializer.Serialize(new ZwaveCommandEnvelope(
            InstanceId, correlationId, nodeId, "Binary Switch", 0x25, null, "targetValue", null, true)));
    }

    private IReadOnlyList<DeviceStateMessage> ControllerReports() =>
        [.. _gateway.Statuses().Where(s => s.ExternalId == ZWaveStateExternalIds.ControllerOf(InstanceId))];

    private async Task<bool> ReachableInSnapshotAsync(int nodeId)
    {
        var snapshot = await ((IWorkloadSessionOwner)_bridge).BuildSnapshotAsync(_cts.Token);
        return Reachable(snapshot.States.Last(s => s.ExternalId == $"{InstanceId}:{nodeId}"));
    }

    private static bool Reachable(DeviceStateMessage state) => GetBool(state.Telemetry[ZWaveStateTelemetryKeys.NodeReachable]);

    private static bool GetBool(object value) => value is JsonElement element ? element.GetBoolean() : (bool)value;

    private async Task ReconnectAsync(Func<Task> duringListen)
    {
        var listened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ws.OnStartListening = async () =>
        {
            await duringListen();
            listened.TrySetResult();
        };
        _ws.IsConnected = false;
        await _ws.RaiseDisconnectedAsync("remote_closed");

        using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var loop = _bridge.RunAdapterLoopAsync(loopCts.Token);
        await listened.Task.WaitAsync(TimeSpan.FromSeconds(10), _cts.Token);
        loopCts.Cancel();
        await loop;
    }

    private static NodeAddedEvent SeedNode(int nodeId, params NodeValueInfo[] values) =>
        new(nodeId, new NodeInfo(nodeId, "Maker", "Node", "product", "type", "class", values));

    private static NodeValueInfo SeedValue(int commandClass, string property, object? value) =>
        new(commandClass, "CC", property, null, null, null, null, true, value);

    private static string ValueText(DeviceStateMessage state) => JsonSerializer.Serialize(state.Telemetry["value"]);

    private static NodeValueUpdatedEvent ValueUpdate(int nodeId, int cc, string ccName, string property, string? propertyKey, object? value) =>
        new(nodeId, new NodeValueDescriptor(cc, ccName, property, propertyKey, null, value, null));

    private static string SessionDataKindOf(SessionEnvelope envelope)
    {
        var payload = envelope.Payload!.Value;
        if (payload.TryGetProperty("adapterType", out _) && payload.TryGetProperty("status", out _)) return "health";
        if (payload.TryGetProperty("telemetry", out var t) && t.ValueKind == JsonValueKind.Object) return "state";
        if (payload.TryGetProperty("vendor", out _)) return "discovered";
        return "unknown";
    }

    private static int GetInt(object value) => value switch
    {
        JsonElement je => je.GetInt32(),
        int i => i,
        long l => (int)l,
        _ => Convert.ToInt32(value, CultureInfo.InvariantCulture)
    };
}
