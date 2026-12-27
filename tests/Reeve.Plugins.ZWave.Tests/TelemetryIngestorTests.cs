using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.Protocol;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class TelemetryIngestorTests
{
    private const string AdapterInstanceId = "test-adapter";
    private const int CentralSceneCc = 0x5B;
    private const int SwitchBinaryCc = 0x25;

    [Fact]
    public async Task IngestDiscoveredDevice_WithVendorValuePayload_EmitsTypedDevice_AndFollowingStateParsesCanonically()
    {
        var (plugin, sink, _) = CreatePlugin();
        var ingestor = (IAdapterTelemetryIngestor)plugin;

        await ingestor.IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 5, vendor: "Zooz", model: "Smart Plug", valuesJson: SerializeValues(
                new ZwaveNodeValueDescriptor("Switch Binary", SwitchBinaryCc, null, "currentValue", null, null, null, false, false))),
            CancellationToken.None);

        sink.Discovered.Should().ContainSingle(
            "the vendor value descriptors classify a full typed device, not a flattened Unknown");
        var discovered = sink.Discovered[0];
        discovered.Should().BeOfType<DiscoveredSwitchDevice>();
        discovered.Should().NotBeOfType<DiscoveredUnknownDevice>();
        discovered.SourceId.Should().Be($"{AdapterInstanceId}:5", "identity is threaded from the frame ExternalId");
        discovered.FriendlyName.Should().Be("Smart Plug");

        await ingestor.IngestDeviceStateAsync(
            StateFrame(nodeId: 5, cc: SwitchBinaryCc, ccName: "Switch Binary", property: "currentValue", propertyKey: null, value: true),
            CancellationToken.None);

        sink.TypedStates.Should().ContainSingle("the discovered switch's state parses to a CanonicalDevice");
        sink.TypedStates[0].SourceId.Should().Be($"{AdapterInstanceId}:5");
        sink.TypedStates[0].State.Should().BeAssignableTo<CanonicalDevice>();
        sink.RawStates.Should().BeEmpty("the canonical parse ran, so the raw path is not taken");
    }

    [Fact]
    public async Task IngestDeviceState_DiscoveredSwitch_EmitsCanonicalTypedState_WithRawPayloadRetained()
    {
        var (plugin, sink, _) = CreatePlugin();
        var ingestor = (IAdapterTelemetryIngestor)plugin;

        await ingestor.IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 6, vendor: "Zooz", model: "Relay", valuesJson: SerializeValues(
                new ZwaveNodeValueDescriptor("Switch Binary", SwitchBinaryCc, null, "currentValue", null, null, null, false, false))),
            CancellationToken.None);
        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSwitchDevice>();

        await ingestor.IngestDeviceStateAsync(
            StateFrame(nodeId: 6, cc: SwitchBinaryCc, ccName: "Switch Binary", property: "currentValue", propertyKey: null, value: true),
            CancellationToken.None);

        sink.TypedStates.Should().ContainSingle("a discovered switch's value-update parses to canonical state (typed overload)");
        sink.TypedStates[0].State.Should().BeAssignableTo<CanonicalDevice>();
        sink.TypedStates[0].RawPayload.Should().NotBeNull("the raw vendor payload is retained alongside canonical state");
        sink.RawStates.Should().BeEmpty("when the typed path is taken the raw path must NOT also fire");
        sink.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task IngestDeviceState_CentralSceneOnDiscoveredController_EmitsDeviceEvent_NotStateWrite()
    {
        var (plugin, sink, _) = CreatePlugin();
        var ingestor = (IAdapterTelemetryIngestor)plugin;

        await ingestor.IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 20, vendor: "Aeotec", model: "WallMote", valuesJson: SerializeValues(
                new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "001", "Scene 001", null, false, null),
                new ZwaveNodeValueDescriptor("Central Scene", CentralSceneCc, null, "scene", "002", "Scene 002", null, false, null))),
            CancellationToken.None);
        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSceneControllerDevice>();

        await ingestor.IngestDeviceStateAsync(
            StateFrame(nodeId: 20, cc: CentralSceneCc, ccName: "Central Scene", property: "scene", propertyKey: "002", value: 0x00),
            CancellationToken.None);

        sink.Events.Should().ContainSingle("a scene-controller Central-Scene press is a stateless typed event");
        var (sourceId, @event, _, _) = sink.Events[0];
        sourceId.Should().Be($"{AdapterInstanceId}:20");
        @event.EventType.Should().Be(DeviceEventTypeTokens.ButtonSingleClick);
        @event.Payload.ButtonIndex.Should().Be(2);
        @event.Payload.ClickCount.Should().Be(1);

        sink.TypedStates.Should().BeEmpty("a scene press must NOT write device state");
        sink.RawStates.Should().BeEmpty("a scene press must NOT write device state");
    }

    [Fact]
    public async Task IngestDiscoveredDevice_NoVendorPayload_StillEmits_AndSignalsDegradedFidelityOnce()
    {
        var recording = new RecordingLogger();
        var (plugin, sink, _) = CreatePlugin(recording);
        var ingestor = (IAdapterTelemetryIngestor)plugin;

        await ingestor.IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 7, vendor: "Unknown", model: "Mystery", valuesJson: null),
            CancellationToken.None);

        sink.Discovered.Should().ContainSingle("a discovery must still be emitted — never drop a message");
        sink.Discovered[0].SourceId.Should().Be($"{AdapterInstanceId}:7");
        sink.Discovered[0].Should().BeOfType<DiscoveredUnknownDevice>(
            "with no vendor value payload the classifier has only the scalar fields, so fidelity degrades to Unknown");

        recording.DegradedFidelitySignals.Should().Be(1, "the degraded-fidelity signal must fire exactly once");

        await ingestor.IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 8, vendor: "Unknown", model: "Mystery2", valuesJson: null),
            CancellationToken.None);

        sink.Discovered.Should().HaveCount(2, "the second undocumented device is still emitted");
        recording.DegradedFidelitySignals.Should().Be(1, "a chatty adapter must not flood the log — deduped once per instance");
    }

    [Fact]
    public async Task IngestDiscoveredDevice_NodeWithNothingThePluginMaps_IsUnknownWithoutReportingDegradedFidelity()
    {
        var recording = new RecordingLogger();
        var (plugin, sink, _) = CreatePlugin(recording);

        await ((IAdapterTelemetryIngestor)plugin).IngestDiscoveredDeviceAsync(
            DiscoveryFrame(nodeId: 9, vendor: "Vendor", model: "Remote", valuesJson: "[]"),
            CancellationToken.None);

        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredUnknownDevice>();
        recording.DegradedFidelitySignals.Should().Be(0,
            "the adapter sent the descriptor list; it is empty because the node exposes no command class the plugin maps");
    }

    [Fact]
    public async Task The_plugin_reads_the_same_from_what_the_adapter_forwards_as_from_every_value()
    {
        var fleet = MixedFleet().ToList();
        fleet.SelectMany(node => node.Values).Select(v => v.CommandClass).Where(ZWaveForwardedCommandClasses.Ids.Contains).Distinct()
            .Should().BeEquivalentTo(ZWaveForwardedCommandClasses.Ids, "the fleet must exercise every command class the adapter forwards");
        var (full, fullSink, _) = CreatePlugin();
        var (forwarded, forwardedSink, _) = CreatePlugin();
        static bool Forwarded(int commandClass) => ZWaveForwardedCommandClasses.Ids.Contains(commandClass);

        foreach (var (nodeId, values) in fleet)
        {
            await ((IAdapterTelemetryIngestor)full).IngestDiscoveredDeviceAsync(
                DiscoveryFrame(nodeId, "Vendor", $"Node {nodeId}", SerializeValues(values)), CancellationToken.None);
            await ((IAdapterTelemetryIngestor)forwarded).IngestDiscoveredDeviceAsync(
                DiscoveryFrame(nodeId, "Vendor", $"Node {nodeId}", SerializeValues(values.Where(v => Forwarded(v.CommandClass)).ToArray())),
                CancellationToken.None);
        }
        foreach (var (nodeId, values) in fleet)
        {
            foreach (var value in values)
            {
                var frame = StateFrame(nodeId, value.CommandClass, value.CommandClassName, value.Property, value.PropertyKey, value.CurrentValue);
                await ((IAdapterTelemetryIngestor)full).IngestDeviceStateAsync(frame, CancellationToken.None);
                if (Forwarded(value.CommandClass))
                {
                    await ((IAdapterTelemetryIngestor)forwarded).IngestDeviceStateAsync(frame, CancellationToken.None);
                }
            }
        }

        fullSink.Discovered.Select(d => d.GetType()).Distinct().Should().HaveCountGreaterThan(6,
            "the fleet must cover many device kinds, or agreeing on them proves little");
        forwardedSink.Discovered.Select(d => JsonSerializer.Serialize(d))
            .Should().Equal(fullSink.Discovered.Select(d => JsonSerializer.Serialize(d)));
        fullSink.TypedStates.Should().NotBeEmpty();
        forwardedSink.TypedStates.Select(s => (s.SourceId, JsonSerializer.Serialize(s.State)))
            .Should().Equal(fullSink.TypedStates.Select(s => (s.SourceId, JsonSerializer.Serialize(s.State))));
        forwardedSink.Events.Select(e => (e.SourceId, e.Event.EventType))
            .Should().Equal(fullSink.Events.Select(e => (e.SourceId, e.Event.EventType)));
    }

    private static IEnumerable<(int NodeId, ZwaveNodeValueDescriptor[] Values)> MixedFleet()
    {
        ZwaveNodeValueDescriptor[] Noise() =>
        [
            Descriptor("Configuration", 0x70, null, "5", value: 1),
            Descriptor("Manufacturer Specific", 0x72, null, "manufacturerId", value: 134),
            Descriptor("Version", 0x86, null, "firmwareVersions", value: "1.2"),
        ];

        yield return (21, [Descriptor("Multilevel Switch", 0x26, null, "currentValue", value: 40), .. Noise()]);
        yield return (22, [Descriptor("Multilevel Switch", 0x26, null, "currentValue", value: 70),
            Descriptor("Color Switch", 0x33, null, "currentColor", "red", value: 255), .. Noise()]);
        yield return (23, [Descriptor("Door Lock", 0x62, null, "currentMode", value: 255), Descriptor("Battery", 0x80, null, "level", value: 80),
            Descriptor("User Code", 0x63, null, "userCode", "1", value: "1234"), .. Noise()]);
        yield return (24, [Descriptor("Thermostat Setpoint", 0x43, null, "setpoint", "1", value: 21.5),
            Descriptor("Thermostat Mode", 0x40, null, "mode", value: 1), Descriptor("Multilevel Sensor", 0x31, null, "Air temperature", value: 20.1), .. Noise()]);
        yield return (25, [Descriptor("Binary Switch", 0x25, 1, "currentValue", value: true), Descriptor("Binary Switch", 0x25, 2, "currentValue", value: false),
            Descriptor("Meter", 0x32, 1, "value", "65537", value: 12.5), .. Noise()]);
        yield return (26, [Descriptor("Multilevel Sensor", 0x31, null, "Air temperature", value: 22.4), Descriptor("Binary Sensor", 0x30, null, "Any", value: true),
            Descriptor("Notification", 0x71, null, "Home Security", "Motion sensor status", value: 8), Descriptor("Battery", 0x80, null, "level", value: 90), .. Noise()]);
        yield return (27, [Descriptor("Central Scene", 0x5B, null, "scene", "001", value: 0), .. Noise()]);
        yield return (28, [Descriptor("Notification", 0x71, null, "Smoke Alarm", "Sensor status", value: 2), .. Noise()]);
        yield return (29, [Descriptor("Notification", 0x71, null, "Gas Alarm", "Combustible gas status", value: 2),
            Descriptor("Battery", 0x80, null, "level", value: 70), .. Noise()]);
    }

    private static ZwaveNodeValueDescriptor Descriptor(
        string ccName, int cc, int? endpoint, string property, string? propertyKey = null, object? value = null) =>
        new(ccName, cc, endpoint, property, propertyKey, Label: null, Unit: null, Writable: true, CurrentValue: value);

    [Fact]
    public async Task IngestDeviceState_PreservesDoubleUnderscoreKeysInValuePayloadVerbatim()
    {
        var (plugin, sink, _) = CreatePlugin();

        var valueObject = new Dictionary<string, object>
        {
            ["actual"] = 3,
            ["__adapterPubKey"] = "BASE64-PUBKEY==",
            ["__sourceReplica"] = "reeve-0",
        };

        await ((IAdapterTelemetryIngestor)plugin).IngestDeviceStateAsync(
            StateFrame(nodeId: 12, cc: 0x86, ccName: "Version", property: "libraryVersion", propertyKey: null, value: valueObject),
            CancellationToken.None);

        sink.RawStates.Should().ContainSingle("an unmapped CC on an undiscovered node falls to the raw path — never dropped");
        var raw = sink.RawStates[0].StateJson;
        raw.Should().Contain("__adapterPubKey", "__-prefixed keys must survive un-stripped through the ingestor");
        raw.Should().Contain("BASE64-PUBKEY==");
        raw.Should().Contain("__sourceReplica");
        raw.Should().Contain("reeve-0");
    }

    [Fact]
    public void Plugin_ImplementsAdapterTelemetryIngestor()
    {
        var (plugin, _, _) = CreatePlugin();
        (plugin is IAdapterTelemetryIngestor).Should().BeTrue(
            "the data-frame router capability-detects `is IAdapterTelemetryIngestor` off the live instance");
    }

    [Fact]
    public async Task IngestDiscoveredDevice_VendorPayloadAsJsonElement_StillFullFidelity()
    {
        var (plugin, sink, _) = CreatePlugin();
        var valuesJson = SerializeValues(
            new ZwaveNodeValueDescriptor("Switch Binary", SwitchBinaryCc, null, "currentValue", null, null, null, false, false));
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(valuesJson));
        var frame = DiscoveryFrame(nodeId: 9, vendor: "Zooz", model: "Plug", valuesJson: null, valuesOverride: doc.RootElement.Clone());

        await ((IAdapterTelemetryIngestor)plugin).IngestDiscoveredDeviceAsync(frame, CancellationToken.None);

        sink.Discovered.Should().ContainSingle().Which.Should().BeOfType<DiscoveredSwitchDevice>(
            "a JsonElement-valued Metadata entry (wire shape) must reconstruct the same typed device");
    }

    [Theory]
    [InlineData(0x63, "User Code", "userCode")]
    [InlineData(0x83, "User Credential", "credential")]
    public async Task Lock_codes_from_an_older_adapter_never_reach_device_state(int cc, string ccName, string property)
    {
        var (plugin, sink, _) = CreatePlugin();

        await ((IAdapterTelemetryIngestor)plugin).IngestDeviceStateAsync(
            StateFrame(nodeId: 12, cc: cc, ccName: ccName, property: property, propertyKey: "1", value: "1234"),
            CancellationToken.None);

        sink.RawStates.Should().BeEmpty("a lock's codes are physical-access secrets");
    }

    [Fact]
    public async Task Only_the_current_mode_of_a_lock_changes_its_state()
    {
        using var host = new FakePluginHostServices();
        var plugin = new ZWavePlugin(Guid.NewGuid(), new Dictionary<string, string>(), host);
        await plugin.IngestDiscoveredDeviceAsync(TestFrames.Discovered(6, [Descriptor("Door Lock", 0x62, 0, "currentMode")]));

        await plugin.IngestDeviceStateAsync(TestFrames.State(6, 0x62, "Door Lock", "currentMode", null, 255));
        await plugin.IngestDeviceStateAsync(TestFrames.State(6, 0x62, "Door Lock", "targetMode", null, 0));
        await plugin.IngestDeviceStateAsync(TestFrames.State(6, 0x62, "Door Lock", "doorStatus", null, "open"));

        host.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle()
            .Which.State.Should().BeOfType<LockDevice>().Which.LockState.Should().Be(LockStateTokens.Locked);
        host.DeviceEventSink.StateChanges.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unmapped_command_class_is_warned_about_once_per_node()
    {
        var recording = new RecordingLogger();
        var (plugin, sink, _) = CreatePlugin(recording);
        var ingestor = (IAdapterTelemetryIngestor)plugin;

        foreach (var nodeId in new[] { 12, 12, 12, 13 })
        {
            await ingestor.IngestDeviceStateAsync(
                StateFrame(nodeId: nodeId, cc: 0x70, ccName: "Configuration", property: "level", propertyKey: null, value: 1),
                CancellationToken.None);
        }

        sink.RawStates.Should().HaveCount(4, "every value still reaches the host");
        recording.UnmappedCommandClassLevels.Should().Equal(LogLevel.Warning, LogLevel.Debug, LogLevel.Debug, LogLevel.Warning);
    }

    [Theory]
    [InlineData("parameter \"mode\" <é>", null, "Eco & \"Comfort\" ✓", """{"rawCommandClass":"Configuration","Property":"parameter \u0022mode\u0022 \u003C\u00E9\u003E","PropertyKey":null,"Value":"Eco \u0026 \u0022Comfort\u0022 \u2713"}""")]
    [InlineData("level", "21", 21.5, """{"rawCommandClass":"Configuration","Property":"level","PropertyKey":"21","Value":21.5}""")]
    public async Task IngestDeviceState_UnmappedCommandClass_EmitsTheRawValueChangeBytesOfTheAnonymousPayload(
        string property, string? propertyKey, object value, string expected)
    {
        var (plugin, sink, _) = CreatePlugin();

        await ((IAdapterTelemetryIngestor)plugin).IngestDeviceStateAsync(
            StateFrame(nodeId: 12, cc: 0x70, ccName: "Configuration", property: property, propertyKey: propertyKey, value: value),
            CancellationToken.None);

        sink.RawStates.Should().ContainSingle().Which.StateJson.Should().Be(expected);
    }

    private static (ZWavePlugin Plugin, RecordingDeviceEventSink Sink, RecordingLogger? Logger) CreatePlugin(RecordingLogger? logger = null)
    {
        var sink = new RecordingDeviceEventSink();
        var host = Substitute.For<IPluginHostServices>();
        host.DeviceEvents.Returns(sink);
        host.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
        host.Logger.Returns((ILogger?)logger ?? NullLogger.Instance);

        var config = new Dictionary<string, string> { ["AdapterInstanceId"] = AdapterInstanceId };
        return (new ZWavePlugin(Guid.NewGuid(), config, host), sink, logger);
    }

    private static string SerializeValues(params ZwaveNodeValueDescriptor[] values) =>
        JsonSerializer.Serialize(values.ToList());

    private static DiscoveredDeviceMessage DiscoveryFrame(
        int nodeId, string vendor, string model, string? valuesJson, object? valuesOverride = null)
    {
        var metadata = new Dictionary<string, object> { [ZWaveDiscoveryMetadataKeys.NodeId] = nodeId };
        if (valuesOverride is not null)
        {
            metadata[ZWaveDiscoveryMetadataKeys.Values] = valuesOverride;
        }
        else if (valuesJson is not null)
        {
            metadata[ZWaveDiscoveryMetadataKeys.Values] = valuesJson;
        }

        return new DiscoveredDeviceMessage(
            ExternalId: $"{AdapterInstanceId}:{nodeId}",
            Vendor: vendor,
            ProductId: "0x1234",
            Model: model,
            FriendlyName: model,
            Capabilities: null,
            Metadata: metadata);
    }

    private static DeviceStateMessage StateFrame(
        int nodeId, int cc, string ccName, string property, string? propertyKey, object? value, long seq = 1)
    {
        var telemetry = new Dictionary<string, object>
        {
            ["commandClassName"] = ccName,
            ["commandClass"] = cc,
            ["property"] = property,
        };
        if (propertyKey is not null) telemetry["propertyKey"] = propertyKey;
        if (value is not null) telemetry["value"] = value;

        return new DeviceStateMessage(
            ExternalId: $"{AdapterInstanceId}:{nodeId}",
            Telemetry: telemetry,
            Timestamp: DateTimeOffset.UtcNow,
            SequenceNumber: seq);
    }

    private sealed class RecordingLogger : ILogger
    {
        public int DegradedFidelitySignals { get; private set; }

        public List<LogLevel> UnmappedCommandClassLevels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (logLevel == LogLevel.Debug && message.Contains("discovery fidelity degraded", StringComparison.Ordinal))
            {
                DegradedFidelitySignals++;
            }
            if (message.Contains("unmapped command class", StringComparison.Ordinal))
            {
                UnmappedCommandClassLevels.Add(logLevel);
            }
        }
    }

    private sealed class RecordingDeviceEventSink : IDeviceEventSink
    {
        public List<TypedDiscoveredDevice> Discovered { get; } = new();
        public List<(string SourceId, string StateJson)> RawStates { get; } = new();
        public List<(string SourceId, CanonicalDevice State, string? RawPayload)> TypedStates { get; } = new();
        public List<(string SourceId, DeviceEventOccurredEvent Event, string? RawPayload, DateTimeOffset? ObservedAtUtc)> Events { get; } = new();
        public List<string> Removed { get; } = new();

        public Task DeviceDiscoveredAsync(TypedDiscoveredDevice device, CancellationToken cancellationToken)
        {
            Discovered.Add(device);
            return Task.CompletedTask;
        }

        public Task DeviceRemovedAsync(string deviceSourceId, CancellationToken cancellationToken)
        {
            Removed.Add(deviceSourceId);
            return Task.CompletedTask;
        }

        public Task DeviceStateChangedAsync(string deviceSourceId, string stateJson, CancellationToken cancellationToken)
        {
            RawStates.Add((deviceSourceId, stateJson));
            return Task.CompletedTask;
        }

        public Task DeviceStateChangedAsync(string deviceSourceId, CanonicalDevice state, string? rawVendorPayload, CancellationToken cancellationToken)
        {
            TypedStates.Add((deviceSourceId, state, rawVendorPayload));
            return Task.CompletedTask;
        }

        public Task DeviceAvailabilityChangedAsync(string deviceSourceId, bool online, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeviceEventOccurredAsync(
            string deviceSourceId,
            DeviceEventOccurredEvent @event,
            string? rawPayload = null,
            DateTimeOffset? observedAtUtc = null,
            CancellationToken cancellationToken = default)
        {
            Events.Add((deviceSourceId, @event, rawPayload, observedAtUtc));
            return Task.CompletedTask;
        }
    }
}
