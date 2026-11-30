using AwesomeAssertions;
using Reeve.Adapters.ZWave.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.ZWave;
using Xunit;

namespace Reeve.Plugins.ZWave.Tests;

public sealed class ZWaveDescriptorMappingTests
{
    private static ZwaveNodeValueDescriptor Value(
        string ccName, int cc, string property, string? propertyKey = null, string? unit = null) =>
        new(ccName, cc, Endpoint: null, property, propertyKey, Label: null, unit, Writable: true, CurrentValue: null);

    private static TypedDiscoveredDevice Classify(string sourceId, string name, params ZwaveNodeValueDescriptor[] values)
    {
        var discovered = ZWaveCommandClassMapper.ClassifyDiscoveredDevice(sourceId, name, values);
        discovered.Should().NotBeNull("the node's command classes describe a classifiable device");
        return discovered!;
    }

    [Fact]
    public void Thermostat_mode_advertises_canonical_tokens_mapping_off_to_system_off()
    {
        var device = Classify(
            "inst:10", "Living Room Thermostat",
            Value("Thermostat Setpoint", 0x43, "setpoint", "1", "°C"),
            Value("Thermostat Mode", 0x40, "mode"));

        device.Should().BeOfType<DiscoveredClimateDevice>("a node with a Thermostat CC classifies as a climate device");
        var climate = (DiscoveredClimateDevice)device;

        climate.Mode.Should().NotBeNull("a Z-Wave thermostat advertises a system-mode enum");
        climate.Mode!.AllowedValues.Should().Equal(
            new[] { ClimateModeTokens.Heat, ClimateModeTokens.Cool, ClimateModeTokens.SystemOff, ClimateModeTokens.Auto },
            "the four advertised modes map to canonical tokens (off→system_off) in the mapper's input order");
        climate.Mode.AllowedValues.Should().NotContain("off",
            "the vendor 'off' must never leak — it is system_off canonically");
        climate.Mode.AllowedValues.Should().NotContain(ClimateModeTokens.Dry,
            "a heat/cool/off/auto thermostat must NOT over-declare 'dry'");
        climate.Mode.AllowedValues.Should().NotContain(ClimateModeTokens.FanOnly,
            "a heat/cool/off/auto thermostat must NOT over-declare 'fan_only'");
    }

    [Fact]
    public void Thermostat_with_heating_and_cooling_setpoint_types_advertises_both_controllable_canonical_setpoints()
    {
        var device = Classify(
            "inst:20", "Dual-Band Thermostat",
            Value("Thermostat Setpoint", 0x43, "setpoint", "1", "°C"),
            Value("Thermostat Setpoint", 0x43, "setpoint", "2", "°C"),
            Value("Thermostat Mode", 0x40, "mode"));

        var climate = device.Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint.Should().NotBeNull("a dual-band thermostat advertises a heating setpoint");
        climate.HeatingSetpoint!.IsControllable.Should().BeTrue("a dual-band thermostat can be commanded to a heating floor");
        climate.HeatingSetpoint.Unit.Should().Be("°C", "the plugin emits the canonical Celsius setpoint unit");

        climate.CoolingSetpoint.Should().NotBeNull("a dual-band thermostat advertises a cooling setpoint");
        climate.CoolingSetpoint!.IsControllable.Should().BeTrue("a dual-band thermostat can be commanded to a cooling ceiling");
        climate.CoolingSetpoint.Unit.Should().Be("°C");

        climate.TargetTemperature.Should().NotBeNull("the generic single target temperature is advertised too");
    }

    private static ZwaveNodeValueDescriptor Setpoint(string setpointType, string typeName) =>
        new("Thermostat Setpoint", 0x43, Endpoint: null, "setpoint", setpointType, $"Setpoint ({typeName})", "°C",
            Writable: true, CurrentValue: 21.0, PropertyKeyName: typeName);

    [Fact]
    public void A_zwave_js_thermostat_targets_its_numeric_setpoint_types()
    {
        var climate = Classify(
            "inst:23", "Thermostat",
            Setpoint("11", "Energy Save Heating"),
            Setpoint("1", "Heating"),
            Setpoint("2", "Cooling"),
            Value("Thermostat Mode", 0x40, "mode")).Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint!.StateKey.Should().Be("setpoint:1", "zwave-js names the Heating setpoint type 1");
        climate.CoolingSetpoint!.StateKey.Should().Be("setpoint:2", "zwave-js names the Cooling setpoint type 2");
        climate.TargetTemperature!.StateKey.Should().Be("setpoint:1", "the target temperature is the heating setpoint");

        var command = ZWaveCommandClassMapper.TryBuildCommand("inst", 23, climate.TargetTemperature.StateKey, 20.0)!;
        command.Property.Should().Be("setpoint");
        command.PropertyKey.Should().Be("1", "zwave-js rejects a setpoint write without its setpoint type");
    }

    [Fact]
    public void A_cooling_only_thermostat_targets_its_cooling_setpoint()
    {
        var climate = Classify("inst:24", "Cooler", Setpoint("2", "Cooling"))
            .Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint.Should().BeNull();
        climate.TargetTemperature!.StateKey.Should().Be("setpoint:2");
    }

    [Fact]
    public void A_setpoint_report_lands_on_the_key_of_its_setpoint_type()
    {
        var mapped = ZWaveCommandClassMapper.TryMap(new ZwaveValueUpdateEnvelope(
            "inst", 23, "Thermostat Setpoint", 0x43, null, "setpoint", "2", 24.0, "°C", DateTimeOffset.UtcNow, 1, "Cooling"))!;

        mapped.FeatureKey.Should().Be("setpoint:2", "a cooling report must not overwrite the heating setpoint");
        mapped.Value.Should().Be(24.0);
    }

    [Fact]
    public void Thermostat_with_only_a_heating_setpoint_type_omits_the_cooling_setpoint()
    {
        var device = Classify(
            "inst:21", "Heating-Only Thermostat",
            Value("Thermostat Setpoint", 0x43, "setpoint", "1", "°C"),
            Value("Thermostat Mode", 0x40, "mode"));

        var climate = device.Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.HeatingSetpoint.Should().NotBeNull("a heating-only thermostat advertises the heating setpoint");
        climate.CoolingSetpoint.Should().BeNull("a heating-only thermostat declares no cooling setpoint");
    }

    [Fact]
    public void Thermostat_with_an_untyped_setpoint_advertises_no_typed_setpoints()
    {
        var device = Classify(
            "inst:22", "Single-Setpoint Thermostat",
            Value("Thermostat Setpoint", 0x43, "setpoint"),
            Value("Thermostat Mode", 0x40, "mode"));

        var climate = device.Should().BeOfType<DiscoveredClimateDevice>().Subject;

        climate.TargetTemperature.Should().NotBeNull("an untyped setpoint still advertises the generic target temperature");
        climate.TargetTemperature!.IsControllable.Should().BeFalse("zwave-js rejects a setpoint write without a setpoint type");
        climate.HeatingSetpoint.Should().BeNull("an untyped setpoint declares no typed heating setpoint");
        climate.CoolingSetpoint.Should().BeNull("an untyped setpoint declares no typed cooling setpoint");
    }

    [Fact]
    public void DoorLock_lock_state_advertises_advertised_canonical_tokens_only()
    {
        var device = Classify(
            "inst:11", "Front Door Lock",
            Value("Door Lock", 0x62, "targetMode"),
            Value("Battery", 0x80, "level", unit: "%"));

        var @lock = device.Should().BeOfType<DiscoveredLockDevice>().Subject;

        @lock.LockState.Should().NotBeNull("a Door Lock advertises a lock-state enum");
        @lock.LockState.AllowedValues.Should().Equal(
            new[] { LockStateTokens.Locked, LockStateTokens.Unlocked },
            "the Door Lock advertises locked/unlocked only (no jammed/unknown)");
    }

    [Fact]
    public void Dimmer_emits_brightness_in_canonical_percent_not_the_vendor_0_99_scale()
    {
        var device = Classify(
            "inst:12", "Kitchen Dimmer",
            Value("Switch Multilevel", 0x26, "currentValue", unit: "%"));

        var light = device.Should().BeOfType<DiscoveredLightDevice>().Subject;

        light.Brightness.Should().NotBeNull("a Switch Multilevel node advertises a brightness numeric");
        light.Brightness!.MinValue.Should().Be(0d, "vendor 0 → 0 percent");
        light.Brightness.MaxValue.Should().Be(100d,
            "Z-Wave's 0..99 vendor scale (99=100%) → canonical 0–100 (not the raw 99)");
        light.Brightness.Unit.Should().NotBe("%",
            "the plugin must not carry the vendor '%' unit — the catalog supplies canonical 'percent'");
    }
}
