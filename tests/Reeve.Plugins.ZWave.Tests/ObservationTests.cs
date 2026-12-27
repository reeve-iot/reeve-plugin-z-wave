using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.Protocol.Session;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ObservationTests
{
    private const string AdapterInstanceId = "test-adapter";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly WorkloadInstanceRef Instance = new(Guid.NewGuid(), ZWavePlugin.AdapterWorkloadId);

    private static readonly DeviceCommand LockCommand =
        DeviceCommand.Single(DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));

    private static readonly DeviceCommand ClimateCommand =
        DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.heatingSetpoint", 21.5));

    private static readonly DeviceCommand ChannelCommand =
        new(DeviceType.Switch, [DeviceCommandValue.Toggle("switch.channels[2].isOn", true)]);

    [Fact]
    public async Task A_replica_that_observed_the_discovery_translates_typed_commands_exactly_like_the_owner()
    {
        var owner = Replica.Create();
        var follower = Replica.Create();

        foreach (var frame in Fleet())
        {
            await ((IAdapterTelemetryIngestor)owner.Plugin).IngestDiscoveredDeviceAsync(frame, CancellationToken.None);
            await follower.Plugin.ObserveAsync(Observation(SessionDataKinds.Discovered, frame), CancellationToken.None);
        }

        await AssertSameCommandsAsync(owner, follower);
        follower.DeviceEvents.ReceivedCalls().Should().BeEmpty("an observer applies state and leaves every effect to the owner");
    }

    [Fact]
    public async Task A_replica_that_observed_the_reconnect_snapshot_translates_typed_commands_exactly_like_the_owner()
    {
        var owner = Replica.Create();
        var follower = Replica.Create();
        foreach (var frame in Fleet())
        {
            await ((IAdapterTelemetryIngestor)owner.Plugin).IngestDiscoveredDeviceAsync(frame, CancellationToken.None);
        }

        await follower.Plugin.ObserveAsync(Observation("snapshot", new SnapshotPayload(Fleet(), [])), CancellationToken.None);

        await AssertSameCommandsAsync(owner, follower);
        follower.DeviceEvents.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_replica_restored_from_the_owners_checkpoint_translates_typed_commands_exactly_like_the_owner()
    {
        var owner = Replica.Create();
        foreach (var frame in Fleet())
        {
            await ((IAdapterTelemetryIngestor)owner.Plugin).IngestDiscoveredDeviceAsync(frame, CancellationToken.None);
        }

        var checkpoint = await owner.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None);
        checkpoint.Should().NotBeNull();
        checkpoint!.Complete.Should().BeTrue();

        var restored = Replica.Create();
        await restored.Plugin.RestoreCheckpointAsync(Instance, checkpoint.Json, CancellationToken.None);

        await AssertSameCommandsAsync(owner, restored);
    }

    [Fact]
    public async Task A_replica_without_the_discovery_still_refuses_the_typed_command()
    {
        var follower = Replica.Create();

        var act = () => follower.Plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:11", LockCommand, CancellationToken.None);

        await act.Should().ThrowAsync<KeyNotFoundException>();
        follower.Sender.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task After_a_gap_the_checkpoint_is_not_vouched_complete_until_a_whole_one_is_restored()
    {
        var owner = Replica.Create();
        foreach (var frame in Fleet())
        {
            await ((IAdapterTelemetryIngestor)owner.Plugin).IngestDiscoveredDeviceAsync(frame, CancellationToken.None);
        }
        var whole = (await owner.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None))!;

        var follower = Replica.Create();
        await follower.Plugin.ObserveAsync(Observation(SessionDataKinds.Discovered, Fleet()[0]), CancellationToken.None);
        await follower.Plugin.OnObservationGapAsync(new AdapterObservationGap(Instance, ObservationGapReason.SequenceJump), CancellationToken.None);

        (await follower.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None))!.Complete.Should().BeFalse();

        await follower.Plugin.RestoreCheckpointAsync(Instance, whole.Json, CancellationToken.None);

        (await follower.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None))!.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task A_replica_with_nothing_learned_publishes_no_checkpoint()
    {
        var follower = Replica.Create();

        (await follower.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_restore_drops_a_device_the_checkpoint_does_not_hold()
    {
        var owner = Replica.Create();
        await ((IAdapterTelemetryIngestor)owner.Plugin).IngestDiscoveredDeviceAsync(Fleet()[0], CancellationToken.None);
        var checkpoint = (await owner.Plugin.CreateCheckpointAsync(Instance, CancellationToken.None))!;

        var follower = Replica.Create();
        foreach (var frame in Fleet())
        {
            await follower.Plugin.ObserveAsync(Observation(SessionDataKinds.Discovered, frame), CancellationToken.None);
        }
        await follower.Plugin.RestoreCheckpointAsync(Instance, checkpoint.Json, CancellationToken.None);

        await follower.Plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:11", LockCommand, CancellationToken.None);
        var dropped = () => follower.Plugin.SendDeviceCommandAsync($"{AdapterInstanceId}:12", ClimateCommand, CancellationToken.None);
        await dropped.Should().ThrowAsync<KeyNotFoundException>();
        follower.SentPayloads().Should().HaveCount(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_owner_leaves_announcing_a_redescribed_node_to_the_redescribe_whichever_arrives_first(bool frameFirst)
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        if (frameFirst)
        {
            await rig.IngestLockFrameAsync();
            rig.Answer.SetResult(RedescribeRig.Refreshed);
        }
        else
        {
            rig.Answer.SetResult(RedescribeRig.Refreshed);
            await redescribe;
            await rig.IngestLockFrameAsync();
        }

        var result = (RedescribeResult.Described)await redescribe;
        result.Devices.Single().Should().BeOfType<DiscoveredLockDevice>();
        rig.Announced().Should().Equal(["unknown"],
            "the only announcement is the setup's first discovery; the redescribe reports the lock, so the frame it caused must not");

        await rig.IngestLockFrameAsync();
        rig.Announced().Should().Equal(["unknown", "lock"], "only the frame the redescribe caused is absorbed");
    }

    [Fact]
    public async Task A_frame_that_overtook_the_answer_of_a_redescribe_is_not_replaced_by_it()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        await rig.IngestLockFrameAsync();

        rig.Answer.SetResult(RedescribeRig.RefreshedWithoutValues);

        ((RedescribeResult.Described)await redescribe).Devices.Single().Should().BeOfType<DiscoveredLockDevice>();
        var again = (RedescribeResult.Described)await rig.Replica.Plugin.RedescribeDeviceAsync(
            $"{AdapterInstanceId}:14", new RedescribeOptions(), CancellationToken.None);
        again.Devices.Single().Should().BeOfType<DiscoveredLockDevice>();
    }

    [Fact]
    public async Task A_frame_absorbed_by_a_redescribe_that_then_fails_is_announced()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        await rig.IngestLockFrameAsync();
        rig.Announced().Should().Equal("unknown");

        rig.Answer.SetResult(RedescribeRig.NotReady);

        (await redescribe).Should().BeOfType<RedescribeResult.NotSupported>();
        rig.Announced().Should().Equal(["unknown", "lock"], "nothing else reports what the absorbed frame said");
    }

    [Fact]
    public async Task A_failing_announcement_while_settling_leaves_the_redescribe_its_own_result()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        rig.Replica.DeviceEvents.DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredLockDevice), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("the host refused the announcement")));
        var redescribe = rig.StartRedescribe();
        await rig.IngestLockFrameAsync();

        rig.Answer.SetResult(RedescribeRig.NotReady);

        (await redescribe).Should().BeOfType<RedescribeResult.NotSupported>();
        rig.Announced().Should().Equal("unknown", "lock");
    }

    [Fact]
    public async Task A_frame_after_a_failed_redescribe_is_announced_normally()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        rig.Answer.SetResult(RedescribeRig.NotReady);
        await redescribe;

        await rig.IngestLockFrameAsync();

        rig.Announced().Should().Equal("unknown", "lock");
    }

    [Fact]
    public async Task A_redescribe_whose_frame_never_comes_stops_waiting_for_it_at_the_next_discovery_of_another_node()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        rig.Answer.SetResult(RedescribeRig.Refreshed);
        await redescribe;

        await rig.Ingestor.IngestDiscoveredDeviceAsync(Fleet()[0], CancellationToken.None);
        await rig.IngestLockFrameAsync();

        rig.Announced().Should().Equal(["unknown", "lock"], "the redescribe reported its result itself; the later frame is a discovery like any other");
    }

    [Fact]
    public async Task A_redescribe_whose_frame_never_comes_stops_waiting_for_it_once_the_session_is_held_elsewhere()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Local);
        var redescribe = rig.StartRedescribe();
        rig.Answer.SetResult(RedescribeRig.Refreshed);
        await redescribe;

        await rig.Replica.Plugin.ObserveAsync(Observation(SessionDataKinds.Discovered, Fleet()[0]), CancellationToken.None);
        await rig.IngestLockFrameAsync();

        rig.Announced().Should().Equal(["unknown", "lock"], "a replica that observes the adapter no longer holds its session, so no frame of its own is coming");
    }

    [Fact]
    public async Task A_redescribe_with_unsure_ownership_absorbs_nothing()
    {
        var rig = RedescribeRig.Create(WorkloadSessionOwnership.Unknown);
        var redescribe = rig.StartRedescribe();
        await rig.IngestLockFrameAsync();
        rig.Answer.SetResult(RedescribeRig.Refreshed);
        await redescribe;

        rig.Announced().Should().Equal("unknown", "lock");
    }

    private sealed class RedescribeRig
    {
        private static readonly ZwaveNodeValueDescriptor[] LockValues =
            [Value("Door Lock", 0x62, null, "targetMode"), Value("Door Lock", 0x62, null, "currentMode")];

        public static WorkloadCommandAwaitResult Refreshed { get; } = RefreshedWith(LockValues);

        public static WorkloadCommandAwaitResult RefreshedWithoutValues { get; } = RefreshedWith([]);

        private static WorkloadCommandAwaitResult RefreshedWith(ZwaveNodeValueDescriptor[] values) => WorkloadCommandAwaitResult.Completed(
            new AdapterCommandResponse(Guid.Empty, true, null, null, JsonSerializer.Serialize(new ZwaveDiscoveryEnvelope(
                AdapterInstanceId, 14, "node-added", "Vendor", "Mystery", "0x0001", null, null, values, DateTimeOffset.UtcNow))));

        public static WorkloadCommandAwaitResult NotReady { get; } = WorkloadCommandAwaitResult.Completed(
            new AdapterCommandResponse(Guid.Empty, false, ZwaveErrorCodes.ZwaveJsServerNotReady, "the session dropped", null));

        private RedescribeRig(Replica replica) => Replica = replica;

        public Replica Replica { get; }
        public TaskCompletionSource<WorkloadCommandAwaitResult> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IAdapterTelemetryIngestor Ingestor => Replica.Plugin;

        public static RedescribeRig Create(WorkloadSessionOwnership ownership)
        {
            var rig = new RedescribeRig(Replica.Create());
            rig.Replica.Sender.GetSessionOwnershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new ValueTask<WorkloadSessionOwnership>(ownership));
            rig.Replica.Sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(rig.Answer.Task);
            rig.Ingestor.IngestDiscoveredDeviceAsync(Discovery(14, "Mystery"), CancellationToken.None).GetAwaiter().GetResult();
            return rig;
        }

        public Task<RedescribeResult> StartRedescribe() =>
            Replica.Plugin.RedescribeDeviceAsync($"{AdapterInstanceId}:14", new RedescribeOptions(Interview: true), CancellationToken.None).AsTask();

        public Task IngestLockFrameAsync() =>
            Ingestor.IngestDiscoveredDeviceAsync(Discovery(14, "Mystery", LockValues), CancellationToken.None);

        public List<string> Announced() =>
            Replica.DeviceEvents.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceDiscoveredAsync))
                .Select(c => (TypedDiscoveredDevice)c.GetArguments()[0]!)
                .Where(d => d.SourceId == $"{AdapterInstanceId}:14")
                .Select(d => d is DiscoveredLockDevice ? "lock" : "unknown")
                .ToList();
    }

    private static async Task AssertSameCommandsAsync(Replica owner, Replica other)
    {
        foreach (var (sourceId, command) in new[]
                 {
                     ($"{AdapterInstanceId}:11", LockCommand),
                     ($"{AdapterInstanceId}:12", ClimateCommand),
                     ($"{AdapterInstanceId}:13", ChannelCommand),
                 })
        {
            await owner.Plugin.SendDeviceCommandAsync(sourceId, command, CancellationToken.None);
            await other.Plugin.SendDeviceCommandAsync(sourceId, command, CancellationToken.None);
        }

        var ownerPayloads = owner.SentPayloads();
        ownerPayloads.Should().HaveCount(3);
        other.SentPayloads().Should().Equal(ownerPayloads);
    }

    private static List<DiscoveredDeviceMessage> Fleet() =>
    [
        Discovery(11, "Front Door Lock",
            Value("Door Lock", 0x62, null, "targetMode"),
            Value("Door Lock", 0x62, null, "currentMode")),
        Discovery(12, "Hallway Thermostat",
            Value("Thermostat Setpoint", 0x43, null, "setpoint", "1", "°C"),
            Value("Thermostat Setpoint", 0x43, null, "setpoint", "2", "°C"),
            Value("Thermostat Mode", 0x40, null, "mode")),
        Discovery(13, "Double Switch",
            Value("Switch Binary", 0x25, 1, "currentValue"),
            Value("Switch Binary", 0x25, 2, "currentValue")),
    ];

    private static ZwaveNodeValueDescriptor Value(
        string ccName, int cc, int? endpoint, string property, string? propertyKey = null, string? unit = null) =>
        new(ccName, cc, endpoint, property, propertyKey, Label: null, unit, Writable: true, CurrentValue: null);

    private static DiscoveredDeviceMessage Discovery(int nodeId, string label, params ZwaveNodeValueDescriptor[] values) =>
        new(
            ExternalId: $"{AdapterInstanceId}:{nodeId}",
            Vendor: "Vendor",
            ProductId: "0x0001",
            Model: label,
            FriendlyName: label,
            Capabilities: null,
            Metadata: new Dictionary<string, object>
            {
                [ZWaveDiscoveryMetadataKeys.NodeId] = nodeId,
                [ZWaveDiscoveryMetadataKeys.Values] = JsonSerializer.Serialize(values.ToList()),
            });

    private static AdapterObservation Observation<T>(string kind, T payload) =>
        new(Instance, Guid.NewGuid(), 1, kind, JsonSerializer.Serialize(payload, Wire), Guid.NewGuid().ToString("N"),
            DateTimeOffset.UnixEpoch);

    private sealed record Replica(ZWavePlugin Plugin, IWorkloadCommandSender Sender, IDeviceEventSink DeviceEvents)
    {
        public static Replica Create()
        {
            var sender = Substitute.For<IWorkloadCommandSender>();
            sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
                .Returns(WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Guid.Empty, true)));
            var events = Substitute.For<IDeviceEventSink>();
            var host = Substitute.For<IPluginHostServices>();
            host.DeviceEvents.Returns(events);
            host.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
            host.Logger.Returns(NullLogger.Instance);
            host.TryGet<IWorkloadCommandSender>().Returns(sender);
            var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterInstanceId }, host);
            return new Replica(plugin, sender, events);
        }

        public List<string> SentPayloads() =>
            Sender.ReceivedCalls()
                .Where(c => c.GetMethodInfo().Name == nameof(IWorkloadCommandSender.SendAdapterCommandAndAwaitAsync))
                .Select(c => (AdapterCommand)c.GetArguments()[1]!)
                .Select(c => JsonSerializer.Deserialize<ZwaveCommandEnvelope>(c.PayloadJson!)! with { CorrelationId = Guid.Empty })
                .Select(e => JsonSerializer.Serialize(e))
                .ToList();
    }
}
