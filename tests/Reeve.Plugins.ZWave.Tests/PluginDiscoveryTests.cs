using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class PluginDiscoveryTests
{
    private const string AdapterInstanceId = "test-adapter";

    private static (ZWavePlugin plugin, IDeviceEventSink sink, IPluginAuditSink audit) CreatePlugin()
    {
        var sink = Substitute.For<IDeviceEventSink>();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        sink.DeviceRemovedAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        sink.DeviceStateChangedAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        sink.DeviceAvailabilityChangedAsync(Arg.Any<string>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var auditSink = Substitute.For<IPluginAuditSink>();
        auditSink.WriteAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Guid?>(), Arg.Any<Guid?>(), Arg.Any<object?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var hostServices = Substitute.For<IPluginHostServices>();
        hostServices.DeviceEvents.Returns(sink);
        hostServices.AuditSink.Returns(auditSink);
        hostServices.Logger.Returns(NullLogger.Instance);

        var config = new Dictionary<string, string>
        {
            ["AdapterInstanceId"] = AdapterInstanceId
        };

        var plugin = new ZWavePlugin(Guid.NewGuid(), config, hostServices);
        return (plugin, sink, auditSink);
    }

    private static Task InjectDiscoveryAsync(ZWavePlugin plugin, ZwaveDiscoveryEnvelope envelope)
    {
        var method = typeof(ZWavePlugin)
            .GetMethod("ProcessDiscoveryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var result = method.Invoke(plugin, new object[] { envelope });
        return (Task)result!;
    }

    [Fact]
    public async Task ProcessDiscoveryAsync_NodeAdded_SwitchMultilevel_CallsDeviceDiscoveredWithLightDevice()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 2,
            EventKind: "node-added",
            Manufacturer: "Fibaro",
            Label: "Dimmer 2",
            ProductId: "0x1000",
            ProductType: "0x0203",
            DeviceClass: "binary",
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Switch Multilevel", 0x26, null, "currentValue", null, null, "%", false, 0)
            },
            Timestamp: DateTimeOffset.UtcNow);

        await InjectDiscoveryAsync(plugin, discovery);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredLightDevice && d.SourceId == $"{AdapterInstanceId}:2"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessDiscoveryAsync_NodeAdded_DoorLock_CallsDeviceDiscoveredWithLockDevice()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 9,
            EventKind: "node-added",
            Manufacturer: "Yale",
            Label: "Smart Lock",
            ProductId: null,
            ProductType: null,
            DeviceClass: null,
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Door Lock", 0x62, null, "targetMode", null, null, null, true, "locked"),
                new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 90)
            },
            Timestamp: DateTimeOffset.UtcNow);

        await InjectDiscoveryAsync(plugin, discovery);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredLockDevice && d.SourceId == $"{AdapterInstanceId}:9"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessDiscoveryAsync_NodeAdded_SensorMultilevel_CallsDeviceDiscoveredWithSensorDevice()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 5,
            EventKind: "node-added",
            Manufacturer: "Aeotec",
            Label: "MultiSensor 7",
            ProductId: null,
            ProductType: null,
            DeviceClass: null,
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Sensor Multilevel", 0x31, null, "Air temperature", "Air temperature", "Temperature", "°C", false, 22.5),
                new ZwaveNodeValueDescriptor("Sensor Multilevel", 0x31, null, "Humidity", "Humidity", "Humidity", "%", false, 60),
                new ZwaveNodeValueDescriptor("Battery", 0x80, null, "level", null, null, "%", false, 80)
            },
            Timestamp: DateTimeOffset.UtcNow);

        await InjectDiscoveryAsync(plugin, discovery);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d is DiscoveredSensorDevice && d.SourceId == $"{AdapterInstanceId}:5"),
            Arg.Any<CancellationToken>());

        var capturedDevice = (DiscoveredSensorDevice)sink.ReceivedCalls()
            .Single(c => c.GetMethodInfo().Name == "DeviceDiscoveredAsync")
            .GetArguments()[0]!;

        capturedDevice.Temperature.Should().NotBeNull();
        capturedDevice.Temperature!.StateKey.Should().Be("temperature");
        capturedDevice.Humidity.Should().NotBeNull();
        capturedDevice.BatteryLevel.Should().NotBeNull();
    }

    [Fact]
    public async Task An_excluded_node_marks_its_device_unavailable_and_keeps_it()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 7,
            EventKind: "node-added",
            Manufacturer: "Fibaro",
            Label: "FGS-223",
            ProductId: null,
            ProductType: null,
            DeviceClass: null,
            Values: null,
            Timestamp: DateTimeOffset.UtcNow);
        await InjectDiscoveryAsync(plugin, discovery);
        sink.ClearReceivedCalls();

        await ((IAdapterTelemetryIngestor)plugin).IngestDeviceStateAsync(
            new Reeve.Adapters.Protocol.DeviceStateMessage(
                ExternalId: $"{AdapterInstanceId}:7",
                Telemetry: new Dictionary<string, object> { [ZWaveStateTelemetryKeys.NodeRemoved] = true },
                Timestamp: DateTimeOffset.UtcNow,
                SequenceNumber: 2),
            CancellationToken.None);

        await sink.Received(1).DeviceAvailabilityChangedAsync($"{AdapterInstanceId}:7", false, Arg.Any<CancellationToken>());
        sink.ReceivedCalls().Should().ContainSingle("the device stays; only its availability changes");
        (await plugin.CollectAsync(CancellationToken.None))["knownNodeCount"].Should().Be(0);
    }

    [Fact]
    public async Task ProcessDiscoveryAsync_NodeAdded_FriendlyName_UsesLabel_WhenProvided()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 3,
            EventKind: "node-added",
            Manufacturer: "Zooz",
            Label: "Smart Plug",
            ProductId: null,
            ProductType: null,
            DeviceClass: null,
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Switch Binary", 0x25, null, "currentValue", null, null, null, false, false)
            },
            Timestamp: DateTimeOffset.UtcNow);

        await InjectDiscoveryAsync(plugin, discovery);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.FriendlyName == "Smart Plug"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ProcessDiscoveryAsync_NodeAdded_FriendlyName_FallsBackToManufacturerAndNodeId_WhenNoLabel()
    {
        var (plugin, sink, _) = CreatePlugin();
        var discovery = new ZwaveDiscoveryEnvelope(
            AdapterInstanceId: AdapterInstanceId,
            NodeId: 11,
            EventKind: "node-added",
            Manufacturer: "Fibaro",
            Label: null,
            ProductId: null,
            ProductType: null,
            DeviceClass: null,
            Values: new[]
            {
                new ZwaveNodeValueDescriptor("Switch Binary", 0x25, null, "currentValue", null, null, null, false, false)
            },
            Timestamp: DateTimeOffset.UtcNow);

        await InjectDiscoveryAsync(plugin, discovery);

        await sink.Received(1).DeviceDiscoveredAsync(
            Arg.Is<TypedDiscoveredDevice>(d => d.FriendlyName == "Fibaro Node 11"),
            Arg.Any<CancellationToken>());
    }
}
