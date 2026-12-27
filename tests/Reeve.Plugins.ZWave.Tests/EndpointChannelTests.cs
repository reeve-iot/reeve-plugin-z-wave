using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class EndpointChannelTests
{
    private const string AdapterId = "a";
    private static readonly IReadOnlyList<ZwaveNodeValueDescriptor> TwoEndpoints =
    [
        new("Switch Binary", 0x25, 1, "currentValue", null, "Remaining duration", null, true, false, EndpointLabel: "Left"),
        new("Switch Binary", 0x25, 2, "currentValue", null, "Remaining duration", null, true, false, EndpointLabel: "Right")
    ];

    [Fact]
    public void Switch_endpoints_are_declared_as_controllable_channels()
    {
        var discovered = (DiscoveredSwitchDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", TwoEndpoints);

        discovered.Channels.Should().HaveCount(2);
        discovered.Channels.Select(c => (c.Index, c.SourceId, c.Name, c.IsControllable)).Should().Equal(
            (1, "1", "Left", true), (2, "2", "Right", true));
    }

    [Fact]
    public async Task Discovery_returns_channel_records_for_the_host_descriptor_mapper()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        await InjectDiscoveryAsync(plugin, TwoEndpoints);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.GetType() == typeof(DiscoveredSwitchDevice) &&
                ((DiscoveredSwitchDevice)device).Channels.Count == 2 &&
                ((DiscoveredSwitchDevice)device).Channels.ElementAt(0).Index == 1 && ((DiscoveredSwitchDevice)device).Channels.ElementAt(0).SourceId == "1" && ((DiscoveredSwitchDevice)device).Channels.ElementAt(0).Name == "Left" && ((DiscoveredSwitchDevice)device).Channels.ElementAt(0).IsControllable &&
                ((DiscoveredSwitchDevice)device).Channels.ElementAt(1).Index == 2 && ((DiscoveredSwitchDevice)device).Channels.ElementAt(1).SourceId == "2" && ((DiscoveredSwitchDevice)device).Channels.ElementAt(1).Name == "Right" && ((DiscoveredSwitchDevice)device).Channels.ElementAt(1).IsControllable),
            Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeviceCapabilitiesChangedAsync(
            Arg.Any<string>(), Arg.Any<CapabilityAvailabilityDescriptor>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Root_only_discovery_returns_a_single_root_channel_without_redeclaring_capabilities()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);
        var root = new[] { new ZwaveNodeValueDescriptor("Switch Binary", 0x25, null, "currentValue", null, null, null, true, false) };

        await InjectDiscoveryAsync(plugin, root);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(device => device.GetType() == typeof(DiscoveredSwitchDevice) &&
                ((DiscoveredSwitchDevice)device).Channels.Count == 1 && ((DiscoveredSwitchDevice)device).Channels.Single().SourceId == null && ((DiscoveredSwitchDevice)device).Channels.Single().StateKey == "state"),
            Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeviceCapabilitiesChangedAsync(
            Arg.Any<string>(), Arg.Any<CapabilityAvailabilityDescriptor>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Channel_two_command_targets_endpoint_two()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", TwoEndpoints);
        var command = new DeviceCommand(DeviceType.Switch,
            [DeviceCommandValue.Toggle("switch.channels[2].isOn", true)]);

        var feature = ZWaveCommandTranslator.Translate(command, discovered).Single();
        var envelope = ZWaveCommandClassMapper.TryBuildCommand("a", 2, feature.Key, feature.Value);

        envelope.Should().NotBeNull();
        envelope!.Endpoint.Should().Be(2);
    }

    [Fact]
    public void Endpoint_two_state_is_parsed_into_channel_two()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", TwoEndpoints);
        var update = new ZwaveValueUpdateEnvelope("a", 2, "Switch Binary", 0x25, 2,
            "currentValue", null, true, null, DateTimeOffset.UtcNow, 1);
        var mapped = ZWaveCommandClassMapper.TryMap(update, discovered)!;
        var canonical = (SwitchDevice)ZWaveStateParser.Parse(discovered, Guid.NewGuid(), "a:2", "Double",
            JsonSerializer.Serialize(new Dictionary<string, object?> { [mapped.FeatureKey] = mapped.Value }), true, null)!;

        canonical.Channels.Should().Contain(c => c.Index == 2 && c.IsOn);
    }

    [Fact]
    public void A_value_label_does_not_name_a_channel()
    {
        var generic = TwoEndpoints.Select(v => v with { EndpointLabel = null }).ToArray();

        var discovered = (DiscoveredSwitchDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", generic);

        discovered.Channels.Select(c => c.Name).Should().Equal("Channel 1", "Channel 2");
    }

    [Fact]
    public void Endpoint_label_names_the_channel()
    {
        var labelled = new[] { TwoEndpoints[0] with { EndpointLabel = "Kitchen" }, TwoEndpoints[1] with { EndpointLabel = null } };

        var discovered = (DiscoveredSwitchDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", labelled);

        discovered.Channels.Select(c => c.Name).Should().Equal("Kitchen", "Channel 2");
    }

    [Fact]
    public void Switch_binary_on_an_endpoint_of_a_light_keeps_the_state_key()
    {
        var light = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Dimmer",
        [
            new("Switch Multilevel", 0x26, null, "currentValue", null, null, null, true, 0),
            new("Switch Binary", 0x25, 1, "currentValue", null, null, null, true, false)
        ]);
        var update = new ZwaveValueUpdateEnvelope("a", 2, "Switch Binary", 0x25, 1,
            "currentValue", null, true, null, DateTimeOffset.UtcNow, 1);

        ZWaveCommandClassMapper.TryMap(update, light)!.FeatureKey.Should().Be("state");
    }

    [Fact]
    public void A_state_payload_for_one_channel_leaves_the_others_unknown_not_off()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Double", TwoEndpoints);

        var canonical = (SwitchDevice)ZWaveStateParser.Parse(discovered, Guid.NewGuid(), "a:2", "Double",
            "{\"state_ep2\":true}", true, null)!;

        canonical.Channels.Select(c => c.Index).Should().Equal(2);
    }

    [Fact]
    public async Task Channel_command_reaches_the_adapter_with_the_endpoint()
    {
        var sink = CreateSink();
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadCommandAwaitResult.Completed(new AdapterCommandResponse(Guid.Empty, true)));
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns(sender);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);
        await InjectDiscoveryAsync(plugin, TwoEndpoints);

        await plugin.SendDeviceCommandAsync("a:2",
            new DeviceCommand(DeviceType.Switch, [DeviceCommandValue.Toggle("switch.channels[2].isOn", true)]), CancellationToken.None);

        var sent = (AdapterCommand)sender.ReceivedCalls()
            .Single(call => call.GetMethodInfo().Name == nameof(IWorkloadCommandSender.SendAdapterCommandAndAwaitAsync)).GetArguments()[1]!;
        JsonSerializer.Deserialize<ZwaveCommandEnvelope>(sent.PayloadJson!)!.Endpoint.Should().Be(2);
    }

    [Fact]
    public async Task Discovery_snapshot_seeds_channel_one_and_endpoint_two_update_preserves_it()
    {
        var sink = CreateSink();
        var plugin = CreatePlugin(sink);
        var snapshot = new[]
        {
            TwoEndpoints[0] with { CurrentValue = true },
            TwoEndpoints[1] with { CurrentValue = false }
        };

        await InjectDiscoveryAsync(plugin, snapshot);
        await InjectValueAsync(plugin, 2, true);

        var state = sink.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync))
            .Select(call => call.GetArguments().OfType<CanonicalDevice>().FirstOrDefault())
            .Where(state => state is not null)
            .Last();
        ((SwitchDevice)state!).Channels.Select(c => (c.Index, c.IsOn))
            .Should().Contain((1, true)).And.Contain((2, true));
    }

    [Fact]
    public async Task Root_switch_update_is_ignored_when_endpoint_channels_exist()
    {
        var sink = CreateSink();
        var plugin = CreatePlugin(sink);
        await InjectDiscoveryAsync(plugin, TwoEndpoints);

        await InjectValueAsync(plugin, null, true);

        await sink.DidNotReceive().DeviceStateChangedAsync(
            Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Root_only_switch_update_still_changes_its_channel()
    {
        var sink = CreateSink();
        var plugin = CreatePlugin(sink);
        await InjectDiscoveryAsync(plugin,
            [new("Switch Binary", 0x25, null, "currentValue", null, null, null, true, false)]);

        await InjectValueAsync(plugin, null, true);

        await sink.Received(1).DeviceStateChangedAsync(
            Arg.Any<string>(),
            Arg.Is<CanonicalDevice>(state => state.GetType() == typeof(SwitchDevice) && ((SwitchDevice)state).Channels.Single().IsOn),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Root_only_switch_has_one_root_channel_keyed_state()
    {
        var discovered = (DiscoveredSwitchDevice)ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Single",
            [new("Switch Binary", 0x25, null, "currentValue", null, null, null, true, false)]);

        discovered.Channels.Should().ContainSingle().Which.StateKey.Should().Be("state");
        discovered.Channels.Single().SourceId.Should().BeNull();
    }

    [Fact]
    public void Root_only_switch_commands_still_target_the_root_endpoint()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("a:2", "Single",
            [new("Switch Binary", 0x25, null, "currentValue", null, null, null, true, false)]);
        var command = new DeviceCommand(DeviceType.Switch,
            [DeviceCommandValue.Toggle("switch.channels[1].isOn", true)]);

        var feature = ZWaveCommandTranslator.Translate(command, discovered).Single();
        var envelope = ZWaveCommandClassMapper.TryBuildCommand("a", 2, feature.Key, feature.Value);

        envelope.Should().NotBeNull();
        envelope!.Endpoint.Should().BeNull();
    }

    [Fact]
    public void Switch_binary_mapping_ignores_non_current_or_non_boolean_values()
    {
        var otherProperty = new ZwaveValueUpdateEnvelope("a", 2, "Switch Binary", 0x25, 2,
            "targetValue", null, true, null, DateTimeOffset.UtcNow, 1);
        var nonBoolean = otherProperty with { Property = "currentValue", Value = 1 };

        ZWaveCommandClassMapper.TryMap(otherProperty).Should().BeNull();
        ZWaveCommandClassMapper.TryMap(nonBoolean).Should().BeNull();
    }

    [Fact]
    public async Task Redescribe_refreshes_the_known_device_and_returns_the_new_endpoint_set()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.GetSessionOwnershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionOwnership>(WorkloadSessionOwnership.Local));
        var refreshedValues = new[]
        {
            new ZwaveNodeValueDescriptor("Switch Binary", 0x25, 2, "currentValue", null, null, null, true, false, EndpointLabel: "Right"),
            new ZwaveNodeValueDescriptor("Switch Binary", 0x25, 3, "currentValue", null, null, null, true, false)
        };
        var refreshed = new ZwaveDiscoveryEnvelope(AdapterId, 2, "node-added", null, "Double", null, null, null,
            refreshedValues, DateTimeOffset.UtcNow);
        var response = new AdapterCommandResponse(Guid.Empty, true, null, null, JsonSerializer.Serialize(refreshed));
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadCommandAwaitResult.Completed(response)));
        var audit = Substitute.For<IPluginAuditSink>();
        audit.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.AuditSink.Returns(audit);
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns(sender);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        await InjectDiscoveryAsync(plugin, TwoEndpoints);
        var result = (RedescribeResult.Described)await plugin.RedescribeDeviceAsync(
            "a:2", new RedescribeOptions(Interview: true, IncludeHistory: false), CancellationToken.None);

        ((DiscoveredSwitchDevice)result.Devices.Single()).Channels
            .Select(channel => (channel.Index, channel.SourceId, channel.Name))
            .Should().Equal((2, "2", "Right"), (3, "3", "Channel 3"));
        result.ReplacesSourceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Redescribe_reports_an_unknown_device_as_unreachable()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.GetSessionOwnershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionOwnership>(WorkloadSessionOwnership.Local));
        var unknownResponse = new AdapterCommandResponse(Guid.Empty, false, ZwaveErrorCodes.UnknownNode, "unknown", null);
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadCommandAwaitResult.Completed(unknownResponse)));
        host.TryGet<IWorkloadCommandSender>().Returns(sender);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        var result = await plugin.RedescribeDeviceAsync("a:999", new RedescribeOptions(true, false), CancellationToken.None);

        result.Should().BeOfType<RedescribeResult.Unreachable>().Which.Reason.Should().Contain("a:999");
    }

    [Fact]
    public async Task Redescribe_reports_unknown_before_the_first_discovery()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        var result = await plugin.RedescribeDeviceAsync("a:2", new RedescribeOptions(), CancellationToken.None);

        result.Should().BeOfType<RedescribeResult.Unreachable>().Which.Reason.Should().Contain("a:2");
    }

    [Fact]
    public async Task Redescribe_returns_not_owner_only_for_a_remote_session_owner()
    {
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.GetSessionOwnershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionOwnership>(WorkloadSessionOwnership.Remote));
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns(sender);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        var result = await plugin.RedescribeDeviceAsync("a:2", new RedescribeOptions(Interview: true), CancellationToken.None);

        result.Should().BeOfType<RedescribeResult.NotOwner>();
    }

    [Fact]
    public async Task Redescribe_maps_an_old_adapter_unknown_refresh_action_to_not_supported()
    {
        var sender = Substitute.For<IWorkloadCommandSender>();
        sender.GetSessionOwnershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<WorkloadSessionOwnership>(WorkloadSessionOwnership.Local));
        var unsupported = new AdapterCommandResponse(Guid.Empty, false, "unknown_action", "not supported", null);
        sender.SendAdapterCommandAndAwaitAsync(Arg.Any<string>(), Arg.Any<AdapterCommand>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(WorkloadCommandAwaitResult.Completed(unsupported)));
        var host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.TryGet<IWorkloadCommandSender>().Returns(sender);
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);

        var result = await plugin.RedescribeDeviceAsync("a:2", new RedescribeOptions(Interview: true), CancellationToken.None);

        result.Should().BeOfType<RedescribeResult.NotSupported>();
    }

    private static Task InjectDiscoveryAsync(ZWavePlugin plugin, IReadOnlyList<ZwaveNodeValueDescriptor> values)
    {
        var message = new ZwaveDiscoveryEnvelope(AdapterId, 2, "node-added", null, "Double", null, null, null,
            values, DateTimeOffset.UtcNow);
        var method = typeof(ZWavePlugin).GetMethod("ProcessDiscoveryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(plugin, [message])!;
    }

    private static Task InjectValueAsync(ZWavePlugin plugin, int? endpoint, bool value)
    {
        var message = new ZwaveValueUpdateEnvelope(AdapterId, 2, "Switch Binary", 0x25, endpoint,
            "currentValue", null, value, null, DateTimeOffset.UtcNow, 1);
        var method = typeof(ZWavePlugin).GetMethod("ProcessValueUpdateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return (Task)method.Invoke(plugin, [JsonSerializer.Serialize(message)])!;
    }

    private static IDeviceEventSink CreateSink()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        return sink;
    }

    private static ZWavePlugin CreatePlugin(IDeviceEventSink sink)
    {
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.Logger.Returns(NullLogger.Instance);
        return new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterId }, host);
    }
}
