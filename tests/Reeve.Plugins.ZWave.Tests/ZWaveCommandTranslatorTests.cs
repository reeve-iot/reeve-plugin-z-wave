using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveCommandTranslatorTests
{
    [Fact]
    public void Lock_lockState_locked_writes_lock_state_key_255_int()
    {
        var discovered = LockWith();
        var command = DeviceCommand.Single(
            DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("lock_state").WhoseValue.Should().Be(255,
            "canonical `locked` → the numeric DoorLockMode 255 (Secured) on the discovered lock_state key");
        wire["lock_state"].Should().BeOfType<int>(
            "the Z-Wave wire value is a NUMERIC ordinal the adapter forwards verbatim, not a string token");
    }

    [Fact]
    public void Lock_lockState_unlocked_writes_lock_state_key_0_int()
    {
        var discovered = LockWith();
        var command = DeviceCommand.Single(
            DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Unlocked));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("lock_state").WhoseValue.Should().Be(0,
            "canonical `unlocked` → the numeric DoorLockMode 0 (Unsecured), the single canonical ordinal the " +
            "parser's many-int→unlocked map picks on the reverse");
        wire["lock_state"].Should().BeOfType<int>();
    }

    [Fact]
    public void Lock_resolves_the_discovered_lock_state_key_not_a_fixed_key()
    {
        var discovered = new DiscoveredLockDevice(
            SourceId: "default:7", FriendlyName: "Door", SourceTopic: null,
            LockState: new DiscoveredEnumFeature("door_lock_target", "Lock State", IsControllable: true,
                AllowedValues: new[] { "locked", "unlocked" }));
        var command = DeviceCommand.Single(
            DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", LockStateTokens.Locked));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("door_lock_target").WhoseValue.Should().Be(255,
            "the vendor key follows the discovered StateKey — proving registry-driven resolution");
        wire.Should().NotContainKey("lock_state");
    }

    [Theory]
    [InlineData(LockStateTokens.Unknown)]
    [InlineData(LockStateTokens.Jammed)]
    public void Lock_reported_only_token_throws_FormatException_no_fabricated_wire(string reportedOnly)
    {
        var discovered = LockWith();
        var command = DeviceCommand.Single(
            DeviceType.Lock, DeviceCommandValue.Enum("lock.lockState", reportedOnly));

        var act = () => ZWaveCommandTranslator.Translate(command, discovered);

        act.Should().Throw<FormatException>(
            "an unmapped, reported-only canonical token must surface, not silently produce a fabricated wire ordinal");
    }

    [Fact]
    public void Climate_mode_system_off_writes_system_mode_0_int()
    {
        var discovered = ClimateWith(
            mode: new DiscoveredEnumFeature("system_mode", "System Mode", IsControllable: true,
                AllowedValues: new[] { "heat", "cool", "off", "auto" }));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.SystemOff));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("system_mode").WhoseValue.Should().Be(0,
            "canonical `system_off` → the numeric ThermostatMode 0 (Off), the inverse of the parser's 0→system_off");
        wire["system_mode"].Should().BeOfType<int>(
            "climate mode is a NUMERIC ordinal on the wire (not a string token)");
    }

    [Theory]
    [InlineData(ClimateModeTokens.SystemOff, 0)]
    [InlineData(ClimateModeTokens.Heat, 1)]
    [InlineData(ClimateModeTokens.Cool, 2)]
    [InlineData(ClimateModeTokens.Auto, 3)]
    [InlineData(ClimateModeTokens.FanOnly, 6)]
    [InlineData(ClimateModeTokens.Dry, 8)]
    public void Climate_mode_maps_each_supported_token_to_its_canonical_ordinal(string canonical, int expectedWire)
    {
        var discovered = ClimateWith(
            mode: new DiscoveredEnumFeature("system_mode", "System Mode", IsControllable: true,
                AllowedValues: new[] { "heat", "cool", "off", "auto" }));
        var command = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", canonical));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("system_mode").WhoseValue.Should().Be(expectedWire,
            "each canonical climate mode emits its single canonical ThermostatMode ordinal, mirroring the parser");
        wire["system_mode"].Should().BeOfType<int>();
    }

    [Fact]
    public void Climate_targetTemperature_writes_discovered_setpoint_key_celsius_identity()
    {
        var discovered = ClimateWith(
            target: new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, Unit: "°C"),
            mode: new DiscoveredEnumFeature("system_mode", "System Mode", IsControllable: true,
                AllowedValues: new[] { "heat", "cool", "off", "auto" }));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.5));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("setpoint").WhoseValue.Should().Be(21.5,
            "target temperature is the discovered setpoint key, °C on both sides — identity");
    }

    [Fact]
    public void Climate_multi_capability_command_writes_exactly_the_mapped_vendor_keys()
    {
        var discovered = ClimateWith(
            target: new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, Unit: "°C"),
            mode: new DiscoveredEnumFeature("system_mode", "System Mode", IsControllable: true,
                AllowedValues: new[] { "heat", "cool", "off", "auto" }));
        var command = new DeviceCommand(DeviceType.Climate, new[]
        {
            DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat),
            DeviceCommandValue.Number("climate.targetTemperature", 22.0),
        });

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["system_mode"] = 1,
            ["setpoint"] = 22.0,
        }, "a multi-capability climate command produces exactly the mapped set-value patch (mode ordinal + setpoint °C)");
    }

    [Fact]
    public void Climate_heatingSetpoint_writes_the_discovered_typed_heating_key_celsius_identity()
    {
        var discovered = ClimateWith(
            heatingSetpoint: new DiscoveredNumericFeature("setpoint:1", "Heating Setpoint", IsControllable: true, Unit: "°C"));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Number("climate.heatingSetpoint", 19.0));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("setpoint:1").WhoseValue.Should().Be(19.0,
            "the heating setpoint targets the discovered typed setpoint key, °C identity");
        wire.Should().NotContainKey("setpoint", "the typed heating setpoint is NOT the generic type-agnostic setpoint");
    }

    [Fact]
    public void Climate_coolingSetpoint_writes_the_discovered_typed_cooling_key_celsius_identity()
    {
        var discovered = ClimateWith(
            coolingSetpoint: new DiscoveredNumericFeature("setpoint:2", "Cooling Setpoint", IsControllable: true, Unit: "°C"));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Number("climate.coolingSetpoint", 25.0));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("setpoint:2").WhoseValue.Should().Be(25.0,
            "the cooling setpoint targets the discovered typed setpoint key, °C identity");
    }

    [Fact]
    public void Climate_both_typed_setpoints_in_one_command_write_exactly_the_two_typed_keys()
    {
        var discovered = ClimateWith(
            heatingSetpoint: new DiscoveredNumericFeature("setpoint:1", "Heating Setpoint", IsControllable: true, Unit: "°C"),
            coolingSetpoint: new DiscoveredNumericFeature("setpoint:2", "Cooling Setpoint", IsControllable: true, Unit: "°C"));
        var command = new DeviceCommand(DeviceType.Climate, new[]
        {
            DeviceCommandValue.Number("climate.heatingSetpoint", 20.0),
            DeviceCommandValue.Number("climate.coolingSetpoint", 24.0),
        });

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["setpoint:1"] = 20.0,
            ["setpoint:2"] = 24.0,
        }, "a dual-band command produces exactly the two typed setpoint entries, °C identity");
    }

    [Fact]
    public void Climate_typed_setpoint_routes_through_TryBuildCommand_to_the_setpoint_property_with_its_type_propertyKey()
    {
        var heating = ZWaveCommandClassMapper.TryBuildCommand("inst", 7, "setpoint:1", 19.0);
        var cooling = ZWaveCommandClassMapper.TryBuildCommand("inst", 7, "setpoint:2", 25.0);

        heating.Should().NotBeNull();
        heating!.CommandClass.Should().Be(0x43, "the typed setpoint is a Thermostat Setpoint command class");
        heating.Property.Should().Be("setpoint", "the typed setpoint writes the `setpoint` property");
        heating.PropertyKey.Should().Be("1", "the setpoint TYPE is carried on the propertyKey so the device's Heating setpoint is targeted");
        heating.Value.Should().Be(19.0);

        cooling!.PropertyKey.Should().Be("2", "the cooling setpoint targets the Cooling setpoint type");
        cooling.Value.Should().Be(25.0);

        ZWaveCommandClassMapper.TryBuildCommand("inst", 7, "setpoint", 21.5).Should().BeNull(
            "a setpoint write without a setpoint type is refused, because zwave-js rejects it");
    }

    [Fact]
    public void A_setpoint_type_the_thermostat_does_not_have_is_refused()
    {
        var discovered = ClimateWith(
            target: new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, Unit: "°C"));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Number("climate.heatingSetpoint", 19.0));

        FluentActions.Invoking(() => ZWaveCommandTranslator.Translate(command, discovered)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void A_mode_is_refused_by_a_thermostat_without_modes()
    {
        var discovered = ClimateWith(
            target: new DiscoveredNumericFeature("setpoint", "Target Temperature", IsControllable: true, Unit: "°C"));
        var command = DeviceCommand.Single(
            DeviceType.Climate, DeviceCommandValue.Enum("climate.mode", ClimateModeTokens.Heat));

        FluentActions.Invoking(() => ZWaveCommandTranslator.Translate(command, discovered)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Root_switch_command_routes_to_root_switch_binary_value()
    {
        var discovered = new DiscoveredSwitchDevice(
            SourceId: "default:9", FriendlyName: "Switch", SourceTopic: null,
            Channels: new[] { new DiscoveredSwitchChannel(1, "Switch", "state", IsControllable: true) });
        var command = DeviceCommand.Single(
            DeviceType.Switch, DeviceCommandValue.Toggle("switch.channels[1].isOn", true));

        var wire = ZWaveCommandTranslator.Translate(command, discovered);

        wire.Should().ContainKey("state").WhoseValue.Should().Be(true);
        var endpointCommand = ZWaveCommandClassMapper.TryBuildCommand("default", 9, "state", true);
        endpointCommand.Should().NotBeNull();
        endpointCommand!.CommandClass.Should().Be(ZWaveCommandClassMapper.CommandClassIds.SwitchBinary);
        endpointCommand.Property.Should().Be("targetValue");
        endpointCommand.Endpoint.Should().BeNull();
    }

    public static TheoryData<TypedDiscoveredDevice, DeviceCommand> DevicesWithoutCommands => new()
    {
        { new DiscoveredSensorDevice("default:10", "Sensor", null), DeviceCommand.Single(DeviceType.Sensor, DeviceCommandValue.Number("sensor.temperature", 21.0)) },
        {
            new DiscoveredLightDevice("default:10", "Dimmer", null, new DiscoveredToggleFeature("state", "State", IsControllable: false)),
            DeviceCommand.Single(DeviceType.Light, DeviceCommandValue.Toggle("light.isOn", true))
        },
        { new DiscoveredUnknownDevice("default:10", "Blind", null), DeviceCommand.Single(DeviceType.Cover, DeviceCommandValue.Number("cover.position", 50)) },
    };

    [Theory]
    [MemberData(nameof(DevicesWithoutCommands))]
    public void A_command_the_plugin_does_not_implement_is_refused(TypedDiscoveredDevice device, DeviceCommand command) =>
        FluentActions.Invoking(() => ZWaveCommandTranslator.Translate(command, device))
            .Should().Throw<InvalidOperationException>().WithMessage("*switches, door locks and thermostats*");

    [Fact]
    public void A_fahrenheit_thermostat_is_sent_its_setpoints_in_fahrenheit()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("default:13", "Thermostat",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Setpoint", 0x43, null, "setpoint", "1", "Setpoint (Heating)", "°F", true, 68.0, PropertyKeyName: "Heating"),
        ]);
        var target = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.targetTemperature", 21.0));
        var heating = DeviceCommand.Single(DeviceType.Climate, DeviceCommandValue.Number("climate.heatingSetpoint", 20.0));

        ZWaveCommandTranslator.Translate(target, discovered).Should().Equal(new Dictionary<string, object?>
        {
            ["setpoint:1"] = 69.8,
        }, "a canonical Celsius target is converted to the thermostat's Fahrenheit scale and written to its heating setpoint");
        ZWaveCommandTranslator.Translate(heating, discovered)["setpoint:1"].Should().Be(68.0);
    }

    [Fact]
    public void A_target_and_a_heating_setpoint_in_one_command_write_the_heating_setpoint_once()
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice("default:14", "Thermostat",
        [
            new Reeve.Adapters.ZWave.Contracts.ZwaveNodeValueDescriptor(
                "Thermostat Setpoint", 0x43, null, "setpoint", "1", "Setpoint (Heating)", "°C", true, 20.0, PropertyKeyName: "Heating"),
        ]);
        var command = new DeviceCommand(DeviceType.Climate, new[]
        {
            DeviceCommandValue.Number("climate.targetTemperature", 21.0),
            DeviceCommandValue.Number("climate.heatingSetpoint", 19.0),
        });

        ZWaveCommandTranslator.Translate(command, discovered).Should().Equal(new Dictionary<string, object?>
        {
            ["setpoint:1"] = 19.0,
        }, "the target temperature of a heating thermostat is its heating setpoint, and the explicit heating value wins");
    }

    private static DiscoveredLockDevice LockWith() =>
        new(
            SourceId: "default:5", FriendlyName: "Front Door", SourceTopic: null,
            LockState: new DiscoveredEnumFeature("lock_state", "Lock State", IsControllable: true,
                AllowedValues: new[] { "locked", "unlocked" }));

    private static DiscoveredClimateDevice ClimateWith(
        DiscoveredNumericFeature? target = null,
        DiscoveredEnumFeature? mode = null,
        DiscoveredNumericFeature? heatingSetpoint = null,
        DiscoveredNumericFeature? coolingSetpoint = null) =>
        new(
            SourceId: "default:6", FriendlyName: "Thermostat", SourceTopic: null,
            CurrentTemperature: new DiscoveredNumericFeature("temperature", "Current Temperature", IsControllable: false, Unit: "°C"),
            TargetTemperature: target,
            Mode: mode,
            HeatingSetpoint: heatingSetpoint,
            CoolingSetpoint: coolingSetpoint);
}
