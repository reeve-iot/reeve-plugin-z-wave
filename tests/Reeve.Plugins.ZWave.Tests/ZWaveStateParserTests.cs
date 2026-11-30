using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;
using Reeve.Plugins.ZWave;
using Xunit;

using CanonicalNs = Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.ZWave.Tests;

public class ZWaveStateParserTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Light_State_IsNotParsed()
    {
        const string lightPayload = """{"brightness":99}""";

        var discovered = new DiscoveredLightDevice(
            SourceId: "default:3",
            FriendlyName: "Z-Wave Dimmer",
            SourceTopic: null,
            State: new DiscoveredToggleFeature("state", "State", IsControllable: false),
            Brightness: new DiscoveredNumericFeature("brightness", "Brightness", IsControllable: false,
                MinValue: 0, MaxValue: 99, Step: 1, Unit: "%"));

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:3", "Z-Wave Dimmer",
            lightPayload, online: true, lastUpdateUtc: null);

        result.Should().BeNull(
            "lights have no typed state: the parser returns null for a light");
    }

    [Fact]
    public void Lock_NumericSecured255_ParsesToCanonicalLocked()
    {
        const string lockPayload = """{"lock_state":255}""";

        var discovered = LockDiscovery("default:4");

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:4", "Z-Wave Deadbolt",
            lockPayload, online: true, lastUpdateUtc: null);

        result.Should().BeOfType<CanonicalNs.LockDevice>(
            "a numeric DoorLockMode maps to a canonical LockDevice");
        var lockDevice = (CanonicalNs.LockDevice)result!;
        lockDevice.LockState.Should().Be(CanonicalNs.LockStateTokens.Locked,
            "numeric DoorLockMode 255 (Secured) must map to canonical 'locked'");
    }

    [Fact]
    public void Climate_NumericAuto3_ParsesToCanonicalAuto()
    {
        const string climatePayload = """{"system_mode":3}""";

        var discovered = ClimateDiscovery("default:11");

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Z-Wave Thermostat",
            climatePayload, online: true, lastUpdateUtc: null);

        result.Should().BeOfType<CanonicalNs.ClimateDevice>(
            "a numeric ThermostatMode maps to a canonical ClimateDevice");
        var climateDevice = (CanonicalNs.ClimateDevice)result!;
        climateDevice.Mode.Should().Be(CanonicalNs.ClimateModeTokens.Auto,
            "numeric ThermostatMode 3 (Auto) must map to canonical 'auto'");
    }

    [Fact]
    public void Climate_NumericOff0_ParsesToCanonicalSystemOff()
    {
        const string climatePayload = """{"system_mode":0}""";

        var discovered = ClimateDiscovery("default:11");

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Z-Wave Thermostat",
            climatePayload, online: true, lastUpdateUtc: null);

        var climateDevice = result.Should().BeOfType<CanonicalNs.ClimateDevice>().Subject;
        climateDevice.Mode.Should().Be(CanonicalNs.ClimateModeTokens.SystemOff,
            "numeric ThermostatMode 0 (Off) must map to canonical 'system_off'");
    }

    [Fact]
    public void Climate_SetpointNumeric_PassesThroughCelsius()
    {
        const string climatePayload = """{"setpoint":21.5}""";

        var discovered = ClimateDiscovery("default:11");

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Z-Wave Thermostat",
            climatePayload, online: true, lastUpdateUtc: null);

        var climateDevice = result.Should().BeOfType<CanonicalNs.ClimateDevice>().Subject;
        climateDevice.TargetTemperature.Should().Be(21.5, "the setpoint is a clean numeric pass-through °C");
        climateDevice.Mode.Should().BeNull("a single-key setpoint message carries no system_mode (sparse)");
        climateDevice.CurrentTemperature.Should().BeNull("the current temperature is absent in this single-key message");
    }

    [Theory]
    [InlineData(255, "locked")]
    [InlineData(0, "unlocked")]
    [InlineData(1, "unlocked")]
    [InlineData(16, "unlocked")]
    [InlineData(17, "unlocked")]
    [InlineData(32, "unlocked")]
    [InlineData(33, "unlocked")]
    public void Lock_EveryDoorLockMode_MapsToCanonical(int numericMode, string expectedCanonical)
    {
        var discovered = LockDiscovery("default:4");
        var raw = $$"""{"lock_state":{{numericMode}}}""";

        var result = (CanonicalNs.LockDevice)ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:4", "Z-Wave Deadbolt", raw, true, null)!;

        result.LockState.Should().Be(expectedCanonical,
            $"numeric DoorLockMode {numericMode} must map to canonical \"{expectedCanonical}\"");
    }

    [Theory]
    [InlineData("""{"lock_state":254}""")]
    [InlineData("""{"lock_state":99}""")]
    [InlineData("""{"battery":55}""")]
    public void Lock_UnknownOrAbsentNumeric_DefaultsToUnknown(string raw)
    {
        var discovered = LockDiscovery("default:4");

        var result = (CanonicalNs.LockDevice)ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:4", "Z-Wave Deadbolt", raw, true, null)!;

        result.LockState.Should().Be(CanonicalNs.LockStateTokens.Unknown,
            "DoorLockMode 254 (Unknown) + any unrecognised/absent numeric defaults to canonical \"unknown\"");
    }

    [Theory]
    [InlineData(0, "system_off")]
    [InlineData(1, "heat")]
    [InlineData(2, "cool")]
    [InlineData(3, "auto")]
    [InlineData(6, "fan_only")]
    [InlineData(7, "heat")]
    [InlineData(8, "dry")]
    [InlineData(10, "auto")]
    [InlineData(11, "heat")]
    [InlineData(12, "cool")]
    public void Climate_EveryMappedThermostatMode_MapsToCanonical(int numericMode, string expectedCanonical)
    {
        var discovered = ClimateDiscovery("default:11");
        var raw = $$"""{"system_mode":{{numericMode}}}""";

        var result = (CanonicalNs.ClimateDevice)ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Z-Wave Thermostat", raw, true, null)!;

        result.Mode.Should().Be(expectedCanonical,
            $"numeric ThermostatMode {numericMode} must map to canonical \"{expectedCanonical}\"");
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(13)]
    [InlineData(15)]
    [InlineData(31)]
    [InlineData(99)]
    public void Climate_NoCanonicalEquivalent_IsCleanMiss_NullMode(int numericMode)
    {
        var discovered = ClimateDiscovery("default:11");
        var raw = $$"""{"system_mode":{{numericMode}}}""";

        var result = (CanonicalNs.ClimateDevice)ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Z-Wave Thermostat", raw, true, null)!;

        result.Mode.Should().BeNull(
            $"numeric ThermostatMode {numericMode} has no canonical equivalent — a clean miss → null Mode");
    }

    [Fact]
    public async Task Plugin_Lock_ProcessValueUpdateAsync_RoutesToTypedPath()
    {
        var hostServices = new FakePluginHostServices();
        var plugin = CreatePlugin(hostServices);

        const int nodeId = 4;
        var sourceId = $"default:{nodeId}";

        InjectIntoRegistry(plugin, sourceId, LockDiscovery(sourceId));

        await InvokeProcessValueUpdateAsync(plugin, nodeId, DoorLockEnvelope(nodeId, mode: 255));

        hostServices.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle(
            cs => cs.DeviceSourceId == sourceId
                  && cs.RawVendorPayload != null
                  && cs.State is CanonicalNs.LockDevice
                  && ((CanonicalNs.LockDevice)cs.State).LockState == CanonicalNs.LockStateTokens.Locked,
            "a registered lock MUST route to the typed canonical path with lock_state 255→'locked' " +
            "and retain the raw vendor payload");

        hostServices.DeviceEventSink.StateChanges.Should().BeEmpty(
            "when the typed canonical path is taken, the raw path MUST NOT also receive the event");
    }

    [Fact]
    public async Task RegistryMiss_UnregisteredSourceId_RoutesToRawPath_NoDrop()
    {
        var hostServices = new FakePluginHostServices();
        var plugin = CreatePlugin(hostServices);

        const int nodeId = 99;
        var sourceId = $"default:{nodeId}";

        await InvokeProcessValueUpdateAsync(plugin, nodeId, SwitchBinaryEnvelope(nodeId, value: true));

        hostServices.DeviceEventSink.CanonicalStateChanges.Should().BeEmpty(
            "an unregistered sourceId has no registry entry — typed path MUST NOT be used");

        hostServices.DeviceEventSink.StateChanges.Should().ContainSingle(
            sc => sc.DeviceSourceId == sourceId,
            "an unregistered sourceId MUST fall back to raw DeviceStateChangedAsync(string) — no drop");
    }

    [Fact]
    public async Task Plugin_CleanSwitch_ProcessValueUpdateAsync_RoutesToTypedPath()
    {
        var hostServices = new FakePluginHostServices();
        var plugin = CreatePlugin(hostServices);

        const int nodeId = 5;
        var sourceId = $"default:{nodeId}";

        var switchDiscovered = new DiscoveredSwitchDevice(
            SourceId: sourceId,
            FriendlyName: "Z-Wave Switch",
            SourceTopic: null,
            Channels: [new DiscoveredSwitchChannel(1, "Switch", "state", IsControllable: true)]);
        InjectIntoRegistry(plugin, sourceId, switchDiscovered);

        await InvokeProcessValueUpdateAsync(plugin, nodeId, SwitchBinaryEnvelope(nodeId, value: true));

        hostServices.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle(
            cs => cs.DeviceSourceId == sourceId && cs.RawVendorPayload != null,
            "a registered clean-type Switch MUST route to the typed canonical path " +
            "and retain the raw vendor payload");

        hostServices.DeviceEventSink.StateChanges.Should().BeEmpty(
            "when the typed canonical path is taken, the raw path MUST NOT also receive the event");
    }

    private static DiscoveredLockDevice LockDiscovery(string sourceId) =>
        new(
            SourceId: sourceId,
            FriendlyName: "Z-Wave Deadbolt",
            SourceTopic: null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                AllowedValues: ["locked", "unlocked"]));

    private static DiscoveredClimateDevice ClimateDiscovery(string sourceId) =>
        new(
            SourceId: sourceId,
            FriendlyName: "Z-Wave Thermostat",
            SourceTopic: null,
            CurrentTemperature: new DiscoveredNumericFeature("temperature", "Current Temperature",
                IsControllable: false, Unit: "°C"),
            TargetTemperature: new DiscoveredNumericFeature("setpoint", "Target Temperature",
                IsControllable: true, Unit: "°C"),
            Mode: new DiscoveredEnumFeature("system_mode", "System Mode", IsControllable: true,
                AllowedValues: ["heat", "cool", "off", "auto"]));

    private static readonly FieldInfo DeviceRegistryField =
        typeof(ZWavePlugin).GetField("_deviceRegistry",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly MethodInfo ProcessValueUpdateAsyncMethod =
        typeof(ZWavePlugin).GetMethod("ProcessValueUpdateAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static ZWavePlugin CreatePlugin(FakePluginHostServices hostServices)
    {
        var config = new Dictionary<string, string>
        {
            ["AdapterInstanceId"] = "default"
        };
        return new ZWavePlugin(Guid.NewGuid(), config, hostServices);
    }

    private static void InjectIntoRegistry(ZWavePlugin plugin, string sourceId, TypedDiscoveredDevice device)
    {
        var registry = (System.Collections.Concurrent.ConcurrentDictionary<string, TypedDiscoveredDevice>)
            DeviceRegistryField.GetValue(plugin)!;
        registry[sourceId] = device;
    }

    private static Task InvokeProcessValueUpdateAsync(ZWavePlugin plugin, int nodeId, string envelopeJson)
    {
        var task = (Task)ProcessValueUpdateAsyncMethod.Invoke(plugin, [envelopeJson])!;
        return task;
    }

    private static string SwitchBinaryEnvelope(int nodeId, bool value)
    {
        return JsonSerializer.Serialize(new
        {
            AdapterInstanceId = "default",
            NodeId = nodeId,
            CommandClass = 0x25,
            CommandClassName = "Switch Binary",
            Endpoint = (int?)null,
            Property = "currentValue",
            PropertyKey = (string?)null,
            Value = (object)value,
            Unit = (string?)null,
            Timestamp = DateTimeOffset.UtcNow,
            SequenceNumber = 1L
        });
    }

    [Fact]
    public void A_sensor_reporting_fahrenheit_is_parsed_to_celsius()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("default:11", "Sensor",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Multilevel Sensor", 0x31, null, "Air temperature", null, "Air temperature", "°F", false, 68.0),
        ]);

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:11", "Sensor", """{"temperature":68}""", online: true, lastUpdateUtc: null);

        result.Should().BeOfType<CanonicalNs.SensorDevice>()
            .Which.Temperature.Should().BeApproximately(20.0, 1e-9, "the canonical temperature is always Celsius");
    }

    [Fact]
    public void A_thermostat_reporting_fahrenheit_is_parsed_to_celsius()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("default:12", "Thermostat",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Setpoint", 0x43, null, "setpoint", "1", "Setpoint (Heating)", "°F", true, 69.8, PropertyKeyName: "Heating"),
        ]);

        var result = ZWaveStateParser.Parse(
            discovered, Guid.NewGuid(), "default:12", "Thermostat", """{"setpoint:1":69.8}""", online: true, lastUpdateUtc: null);

        result.Should().BeOfType<CanonicalNs.ClimateDevice>()
            .Which.TargetTemperature.Should().BeApproximately(21.0, 1e-9, "the canonical setpoint is always Celsius");
    }

    [Fact]
    public async Task A_thermostat_shows_the_current_temperature_its_sensor_reports()
    {
        var hostServices = new FakePluginHostServices();
        var plugin = CreatePlugin(hostServices);
        const int nodeId = 13;
        var sourceId = $"default:{nodeId}";
        InjectIntoRegistry(plugin, sourceId, ZWaveCommandClassMapper.ClassifyDiscoveredDevice(sourceId, "Thermostat",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Setpoint", 0x43, null, "setpoint", "1", "Setpoint (Heating)", "°C", true, 21.0, PropertyKeyName: "Heating"),
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Multilevel Sensor", 0x31, null, "Air temperature", null, "Air temperature", "°C", false, 19.5),
        ]));

        await InvokeProcessValueUpdateAsync(plugin, nodeId,
            ValueEnvelope(nodeId, 0x31, "Multilevel Sensor", "Air temperature", null, 19.5, "°C"));

        hostServices.DeviceEventSink.CanonicalStateChanges.Should().ContainSingle()
            .Which.State.Should().BeOfType<CanonicalNs.ClimateDevice>()
            .Which.CurrentTemperature.Should().Be(19.5, "the thermostat's own sensor reading is its current temperature");
    }

    [Fact]
    public async Task A_command_with_an_untyped_setpoint_is_refused_before_anything_is_sent()
    {
        var hostServices = new FakePluginHostServices();
        var plugin = CreatePlugin(hostServices);
        const int nodeId = 15;
        var sourceId = $"default:{nodeId}";
        InjectIntoRegistry(plugin, sourceId, ZWaveCommandClassMapper.ClassifyDiscoveredDevice(sourceId, "Thermostat",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Setpoint", 0x43, null, "setpoint", null, "Setpoint", "°C", true, 21.0),
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Mode", 0x40, null, "mode", null, "Mode", null, true, 1),
        ]));
        var command = new CanonicalNs.DeviceCommand(CanonicalNs.DeviceType.Climate, new[]
        {
            CanonicalNs.DeviceCommandValue.Enum("climate.mode", CanonicalNs.ClimateModeTokens.Heat),
            CanonicalNs.DeviceCommandValue.Number("climate.targetTemperature", 21.0),
        });

        var send = () => plugin.SendDeviceCommandAsync(sourceId, command, CancellationToken.None);

        (await send.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*'setpoint' is not supported*", "the untyped setpoint is refused before the mode write goes out");
    }

    private static string ValueEnvelope(
        int nodeId, int commandClass, string commandClassName, string property, string? propertyKey, object value, string? unit = null) =>
        JsonSerializer.Serialize(new
        {
            AdapterInstanceId = "default",
            NodeId = nodeId,
            CommandClass = commandClass,
            CommandClassName = commandClassName,
            Endpoint = (int?)null,
            Property = property,
            PropertyKey = propertyKey,
            Value = value,
            Unit = unit,
            Timestamp = DateTimeOffset.UtcNow,
            SequenceNumber = 1L
        });

    private static string DoorLockEnvelope(int nodeId, int mode)
    {
        return JsonSerializer.Serialize(new
        {
            AdapterInstanceId = "default",
            NodeId = nodeId,
            CommandClass = 0x62,
            CommandClassName = "Door Lock",
            Endpoint = (int?)null,
            Property = "currentMode",
            PropertyKey = (string?)null,
            Value = (object)mode,
            Unit = (string?)null,
            Timestamp = DateTimeOffset.UtcNow,
            SequenceNumber = 1L
        });
    }
}
