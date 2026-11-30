using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class CentralSceneProducerTests
{
    private const string AdapterInstanceId = "test-adapter";
    private const int CentralSceneCc = 0x5B;

    [Fact]
    public void ClassifyDiscoveredDevice_CentralSceneOnly_IsSceneController()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "001", "Scene 001", null, false, null),
            new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "002", "Scene 002", null, false, null),
            new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 95)
        };

        var result = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test-adapter:12", "Wall Remote", values);

        result.Should().BeOfType<DiscoveredSceneControllerDevice>(
            because: "a node whose actionable surface is Central Scene (CC 0x5B) is a scene controller / button remote");
        var sc = (DiscoveredSceneControllerDevice)result;
        sc.SourceId.Should().Be("test-adapter:12");
        sc.AvailableEventTypes.Should().BeEquivalentTo(new[] { "001", "002" },
            because: "the discovered scene/button numbers surface as the available event types");
    }

    [Fact]
    public void ClassifyDiscoveredDevice_CentralScenePlusSwitchMultilevel_TakesStatePath_NotSceneController()
    {
        var values = new[]
        {
            new ZwaveNodeValueDescriptor("Switch Multilevel", 0x26, null, "currentValue", null, null, "%", false, 0),
            new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "001", "Scene 001", null, false, null)
        };

        var result = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("test-adapter:13", "Dimmer+Scene", values);

        result.Should().BeOfType<DiscoveredLightDevice>(
            because: "a node carrying real controllable state (Switch Multilevel) takes the state path even if it also emits scenes");
    }

    [Fact]
    public async Task ProcessValueUpdate_CentralScene_EmitsDeviceEvent_AndDoesNotWriteState()
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverSceneControllerAsync(plugin, sink, nodeId: 20);
        sink.ClearReceivedCalls();

        await InjectValueUpdateAsync(plugin, CentralSceneValueUpdate(nodeId: 20, sceneNumber: "002", keyAttribute: 0x00));

        await sink.Received(1).DeviceEventOccurredAsync(
            $"{AdapterInstanceId}:20",
            Arg.Is<DeviceEventOccurredEvent>(e =>
                e.EventType == DeviceEventTypeTokens.ButtonSingleClick &&
                e.Payload.ButtonIndex == 2 &&
                e.Payload.ClickCount == 1),
            Arg.Any<string?>(),
            Arg.Any<DateTimeOffset?>(),
            Arg.Any<CancellationToken>());

        await sink.DidNotReceive().DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeviceStateChangedAsync(
            Arg.Any<string>(), Arg.Any<Reeve.Contracts.Devices.Canonical.CanonicalDevice>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessValueUpdate_CentralSceneHold_EmitsHoldToken()
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverSceneControllerAsync(plugin, sink, nodeId: 21);
        sink.ClearReceivedCalls();

        await InjectValueUpdateAsync(plugin, CentralSceneValueUpdate(nodeId: 21, sceneNumber: "001", keyAttribute: 0x02));

        await sink.Received(1).DeviceEventOccurredAsync(
            $"{AdapterInstanceId}:21",
            Arg.Is<DeviceEventOccurredEvent>(e =>
                e.EventType == DeviceEventTypeTokens.ButtonHold && e.Payload.ButtonIndex == 1),
            Arg.Any<string?>(),
            Arg.Any<DateTimeOffset?>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessValueUpdate_CentralSceneUnknownKeyAttribute_EmitsRawEvent_NeverThrows()
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverSceneControllerAsync(plugin, sink, nodeId: 22);
        sink.ClearReceivedCalls();

        await InjectValueUpdateAsync(plugin, CentralSceneValueUpdate(nodeId: 22, sceneNumber: "003", keyAttribute: 0x05));

        await sink.Received(1).DeviceEventOccurredAsync(
            $"{AdapterInstanceId}:22",
            Arg.Is<DeviceEventOccurredEvent>(e =>
                e.EventType == DeviceEventTypeTokens.Raw && e.Payload.ButtonIndex == 3),
            Arg.Any<string?>(),
            Arg.Any<DateTimeOffset?>(),
            Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0x26, "Multilevel Switch", "Dimmer")]
    [InlineData(0x25, "Binary Switch", "Wall Switch")]
    public async Task A_load_with_scene_buttons_sends_its_presses_as_button_events(int loadCc, string loadCcName, string label)
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverAsync(plugin, nodeId: 21, label,
            new ZwaveNodeValueDescriptor(loadCcName, loadCc, null, "currentValue", null, null, null, false, 0),
            new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "001", "Scene 001", null, false, null));
        sink.ClearReceivedCalls();

        await InjectValueUpdateAsync(plugin, CentralSceneValueUpdate(nodeId: 21, sceneNumber: "001", keyAttribute: 0x03));

        await sink.Received(1).DeviceEventOccurredAsync(
            $"{AdapterInstanceId}:21",
            Arg.Is<DeviceEventOccurredEvent>(e => e.EventType == DeviceEventTypeTokens.ButtonDoubleClick && e.Payload.ButtonIndex == 1),
            Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
        await sink.DidNotReceive().DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(0x26, "Multilevel Switch", "targetValue", 99)]
    [InlineData(0x26, "Multilevel Switch", "duration", 5)]
    [InlineData(0x25, "Binary Switch", "targetValue", true)]
    public async Task A_switch_value_other_than_its_current_one_writes_no_state(int cc, string ccName, string property, object value)
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverAsync(plugin, nodeId: 22, "Load",
            new ZwaveNodeValueDescriptor(ccName, cc, null, "currentValue", null, null, null, false, 0));
        sink.ClearReceivedCalls();

        await InjectValueUpdateAsync(plugin, JsonSerializer.Serialize(new ZwaveValueUpdateEnvelope(
            AdapterInstanceId, 22, ccName, cc, null, property, null, value, null, DateTimeOffset.UtcNow, 1)));

        sink.ReceivedCalls().Should().BeEmpty("only the current value is the switch's state; the target arrives again as currentValue");
    }

    [Theory]
    [InlineData("targetValue", 99)]
    [InlineData("duration", 5)]
    [InlineData("Up", true)]
    public void A_multilevel_switch_value_other_than_its_current_level_is_not_brightness(string property, object value)
    {
        ZWaveCommandClassMapper.TryMap(new ZwaveValueUpdateEnvelope(
            AdapterInstanceId, 21, "Multilevel Switch", 0x26, null, property, null, value, null, DateTimeOffset.UtcNow, 1))
            .Should().BeNull("only currentValue is the dimmer's brightness");
    }

    [Fact]
    public async Task ProcessValueUpdate_CentralScene_SurfacesClusterStablePerMessageIdentity()
    {
        var (plugin, sink) = CreatePlugin();
        await DiscoverSceneControllerAsync(plugin, sink, nodeId: 30);
        sink.ClearReceivedCalls();

        var observed = new DateTimeOffset(2026, 6, 23, 12, 0, 0, TimeSpan.Zero);
        var raw = JsonSerializer.Serialize(new ZwaveValueUpdateEnvelope(
            AdapterInstanceId, 30, "Central Scene", CentralSceneCc, null, "scene", "001",
            Value: 0x00, Unit: null, Timestamp: observed, SequenceNumber: 7));

        await InjectValueUpdateAsync(plugin, raw);

        await sink.Received(1).DeviceEventOccurredAsync(
            $"{AdapterInstanceId}:30",
            Arg.Any<DeviceEventOccurredEvent>(),
            Arg.Is<string?>(r => !string.IsNullOrEmpty(r) && r.Contains("\"sequenceNumber\":7", StringComparison.OrdinalIgnoreCase)),
            Arg.Is<DateTimeOffset?>(o => o == observed),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessValueUpdate_CentralScene_BeforeDiscovery_DoesNotEmitEvent()
    {
        var (plugin, sink) = CreatePlugin();

        await InjectValueUpdateAsync(plugin, CentralSceneValueUpdate(nodeId: 99, sceneNumber: "001", keyAttribute: 0x00));

        await sink.DidNotReceive().DeviceEventOccurredAsync(
            Arg.Any<string>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    private static (ZWavePlugin plugin, IDeviceEventSink sink) CreatePlugin()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceEventOccurredAsync(Arg.Any<string>(), Arg.Any<DeviceEventOccurredEvent>(), Arg.Any<string?>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var hostServices = Substitute.For<IPluginHostServices>();
        hostServices.DeviceEvents.Returns(sink);
        hostServices.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
        hostServices.Logger.Returns(NullLogger.Instance);

        var config = new Dictionary<string, string>
        {
            ["AdapterInstanceId"] = AdapterInstanceId
        };

        return (new ZWavePlugin(Guid.NewGuid(), config, hostServices), sink);
    }

    private static async Task DiscoverSceneControllerAsync(ZWavePlugin plugin, IDeviceEventSink sink, int nodeId)
    {
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId, nodeId, "node-added", "Aeotec", "WallMote", null, null, null,
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "001", "Scene 001", null, false, null),
                new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "002", "Scene 002", null, false, null)
            },
            Timestamp: DateTimeOffset.UtcNow);

        var method = typeof(ZWavePlugin).GetMethod("ProcessDiscoveryAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(plugin, new object[] { discovery })!;

        await sink.Received(1).DeviceDiscoveredAsync(Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSceneControllerDevice), Arg.Any<CancellationToken>());
    }

    private static async Task DiscoverAsync(ZWavePlugin plugin, int nodeId, string label, params ZwaveNodeValueDescriptor[] values)
    {
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId, nodeId, "node-added", "Vendor", label, null, null, null, Values: values, Timestamp: DateTimeOffset.UtcNow);
        var method = typeof(ZWavePlugin).GetMethod("ProcessDiscoveryAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(plugin, new object[] { discovery })!;
    }

    private static string CentralSceneValueUpdate(int nodeId, string sceneNumber, int keyAttribute)
    {
        var envelope = new ZwaveValueUpdateEnvelope(
            AdapterInstanceId, nodeId,
            CommandClassName: "Central Scene",
            CommandClass: CentralSceneCc,
            Endpoint: null,
            Property: "scene",
            PropertyKey: sceneNumber,
            Value: keyAttribute,
            Unit: null,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: 1);
        return JsonSerializer.Serialize(envelope);
    }

    private static async Task InjectValueUpdateAsync(ZWavePlugin plugin, string payloadJson)
    {
        var method = typeof(ZWavePlugin).GetMethod("ProcessValueUpdateAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)method.Invoke(plugin, new object[] { payloadJson })!;
    }
}
